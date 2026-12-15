using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Loads;
using PlaytestOps.Web.Pipelines;
using PlaytestOps.Web.Soaks;
using System.Text.Json;

if (args.Length != 0)
{
    await Replay.Run(args);
    return;
}

await using var database = new SqliteConnection("Data Source=:memory:");
await database.OpenAsync();
await using var services = new ServiceCollection()
    .AddDbContext<ApplicationDbContext>(options => options.UseSqlite(database))
    .BuildServiceProvider();
await using var scope = services.CreateAsyncScope();
var scopes = services.GetRequiredService<IServiceScopeFactory>();
var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
await db.Database.EnsureCreatedAsync();
var checks = 0;
void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException(label);
    checks++;
}

const string passed = "Passed", exceeded = "Threshold exceeded", missing = "Insufficient data", inactive = "Workload not achieved";
int[] targets = [4, 8];
const int seconds = 30;
var baseline = new LoadConfiguration(targets, seconds, 15, 4, 2, 39, new(), false);
var epoch = DateTimeOffset.UnixEpoch;
static Task<bool> UnexpectedCancellation(string _, CancellationToken __) => throw new InvalidOperationException("Unexpected cancellation");
static LoadRequest LoadFor(string key, LoadConfiguration config) => new(key, "fixture", config.Targets, config.HoldSeconds,
    config.SettleSeconds, config.JoinBatchSize, config.JoinIntervalSeconds, config.Seed, config.Thresholds, config.GraphicsEnabled);

async Task<LoadStageResult> Verify(string label, string expected, Func<LoadPlayerObservation, int, LoadPlayerObservation> change,
    LoadThresholds? thresholds = null, bool legacy = false, double offset = 0, int holdSeconds = seconds,
    int hostStartupErrors = 0)
{
    var config = baseline with { Thresholds = thresholds ?? baseline.Thresholds, HoldSeconds = holdSeconds };
    Check(config.ValidationError() == null, label + " configuration");
    var run = new LoadRun { RequestKey = label, BuildId = "fixture", ProjectId = "fixture",
        ConfigurationJson = JsonSerializer.Serialize(config), State = "Finished", CleanupOutcome = "Released" };
    db.LoadRuns.Add(run);
    var stages = new List<LoadStageResult>();
    int sequence = 0;
    int[] priorErrors = [];
    foreach (var stage in LoadMeasurement.EmptyReport(config).Stages)
    {
        var measure = new LoadStageMeasurement(stage, config, priorErrors);
        bool secondStage = stage.Target == 8;
        var start = sequence;
        for (int second = 0; second <= holdSeconds; second++)
        {
            var elapsed = second == 0 ? 0 : second + offset;
            var time = epoch.AddSeconds(start + elapsed);
            var observations = Enumerable.Range(0, stage.Target).Select(index =>
            {
                int prior = secondStage && index < 4 ? holdSeconds * 30 : 0;
                int sent = 30 * second + prior;
                var player = new LoadPlayerObservation(index, $"player-{index}", index + 100, true, 1.0, 256L << 20, 200L << 20,
                    sent, (prior > 0 ? 1 : 0) + (second > 0 ? 1 : 0), index == 0 ? hostStartupErrors : 0, 0,
                    index == 0 ? null : 30, time, [], 0,
                    sent, index == 0 ? 60 : null, index == 0 ? 1.0 : null) { TelemetryUtc = time };
                return secondStage ? change(player, second) : player;
            }).ToArray();
            var machine = new LoadMachineMemory((512L + Math.Abs(12 - second)) << 20,
                (1024L + Math.Abs(16 - second)) << 20, 4096L << 20);
            var observation = new LoadObservation(stage.Target, stage.Target, true, machine, observations);
            measure.Add(observation, elapsed);
            db.LoadSamples.Add(new LoadSample { RunId = run.Id, Sequence = ++sequence, Phase = "Measuring",
                Target = stage.Target, Utc = time.UtcDateTime, ElapsedSeconds = start + elapsed,
                ObservationsJson = JsonSerializer.Serialize(observation) });
        }
        var result = measure.Evaluate(holdSeconds + offset, true) with { MeasurementStartedUtc = epoch.AddSeconds(start).UtcDateTime };
        priorErrors = measure.CumulativeErrors;
        stages.Add(legacy ? result with { Performance = null } : result);
    }
    bool healthy = expected == passed && !legacy;
    var final = stages[^1];
    Check(stages[0].Verdict == passed && final.Verdict == expected, $"{label}: {final.Verdict}. {final.Reason}");
    Check((final.HasPerformanceEvidence() && final.Verdict == passed) == healthy, $"{label} persisted performance evidence");
    run.Verdict = stages.All(r => r.Verdict == passed) ? passed : expected == missing ? "Inconclusive" : "Failed";
    run.ReportJson = JsonSerializer.Serialize(new LoadReport(8, 8, run.Verdict == passed ? 8 : 4, run.Verdict == passed ? null : 8, stages.ToArray(), []));
    await db.SaveChangesAsync();
    var outcome = await PipelineMultiplayerObservation.LoadAsync(scopes, run.Id, LoadFor(label, config), UnexpectedCancellation, CancellationToken.None);
    var release = healthy && stages.All(stage => stage.Errors == 0);
    Check(outcome.Passed == release, $"{label} pipeline outcome: {outcome.Passed}");
    Console.WriteLine($"{label,-26} {final.Verdict,-23} pipeline={outcome.Passed}");
    db.ChangeTracker.Clear();
    return final;
}

static LoadPlayerObservation Sparse(LoadPlayerObservation p, int s) => p with
{
    Inputs = (p.Index < 4 ? 900 : 0) + s / 6, Shots = (p.Index < 4 ? 1 : 0) + (s >= 6 ? 1 : 0)
};

var control = await Verify("Control", passed, (p, _) => p);
Check(control.Performance!.LowestWindowTickRate == 60 && control.Performance.Players.All(p =>
    p is { CoveragePercent: 100, InputsPerSecond: 30, LowestWindowInputsPerSecond: 30, AcceptancePercent: 100,
           LowestWindowAcceptancePercent: 100, LongestGapSeconds: 1 }), "Healthy delta baselines");
Check(control.Performance is { MinimumAvailableRamMiB: 512, MinimumAvailableCommitMiB: 1024 } &&
    control.Performance.Players.All(p => p.AttemptsPerSecond == 30), "Capture independent minima for local machine headroom");
Check(!(control with { HostCpuPercent = null }).HasPerformanceEvidence() &&
    !(control with { Performance = control.Performance with { Players = [null!, ..control.Performance.Players.Skip(1)] } }).HasPerformanceEvidence(),
    "Partial performance summaries cannot qualify a load stage");
var loadId = await db.LoadRuns.Where(row => row.RequestKey == "Control").Select(r => r.Id).SingleAsync();
var loadRequest = LoadFor("Control", baseline);
Task<PipelineActionResult> ObserveLoad(LoadRequest? request = null) =>
    PipelineMultiplayerObservation.LoadAsync(scopes, loadId, request ?? loadRequest, UnexpectedCancellation, CancellationToken.None);
var stageRows = await db.LoadSamples.Where(row => row.RunId == loadId && row.Target == targets[1]).OrderBy(row => row.Sequence).ToArrayAsync();
// Leave the current, passing summary and cleanup receipt untouched. These changes preserve
// row counts and would still qualify if the gate only counted nonnegative counters.
async Task RejectChangedLoad(string reason, Func<LoadPlayerObservation, LoadPlayerObservation> change)
{
    var saved = stageRows.Select(row => row.ObservationsJson).ToArray();
    foreach (var row in stageRows)
    {
        var observed = JsonSerializer.Deserialize<LoadObservation>(row.ObservationsJson)!;
        row.ObservationsJson = JsonSerializer.Serialize(observed with { Players = observed.Players.Select(change).ToArray() });
    }
    await db.SaveChangesAsync();
    Check(!(await ObserveLoad()).Passed, reason);
    for (int i = 0; i < stageRows.Length; i++) stageRows[i].ObservationsJson = saved[i];
    await db.SaveChangesAsync();
}
await RejectChangedLoad("Missing raw client RTT", p => p.Index == 1 ? p with { GameRttMs = null } : p);
await RejectChangedLoad("A stopped client still has nonnegative counters", p => p.Index == 4 ? p with { Inputs = 0, Shots = 0 } : p);
await RejectChangedLoad("Raw host ticks breach the saved limit", p => p.Index == 0 ? p with { ServerTickRate = 2 } : p);
await RejectChangedLoad("Current telemetry requires source times", p => p with { TelemetryUtc = null });
Check(!(await ObserveLoad(loadRequest with { Seed = loadRequest.Seed + 1 })).Passed, "Mismatched load profile");
Check(!(await ObserveLoad(loadRequest with { BuildId = "other" })).Passed, "Mismatched load build");
var storedLoad = await db.LoadRuns.SingleAsync(r => r.Id == loadId);
var originalReport = storedLoad.ReportJson;
var originalStages = JsonSerializer.Deserialize<LoadReport>(originalReport)!;
storedLoad.ReportJson = JsonSerializer.Serialize(originalStages with { Stages = [..originalStages.Stages, originalStages.Stages[^1]] });
await db.SaveChangesAsync();
Check(!(await ObserveLoad()).Passed, "A duplicate stage cannot qualify a release");
storedLoad.ReportJson = originalReport;
await db.SaveChangesAsync();
Check((await ObserveLoad()).Passed, "Restored load evidence qualifies");
var untouched = stageRows[0].ObservationsJson;
var genuine = JsonSerializer.Deserialize<LoadObservation>(untouched)!;
stageRows[0].ObservationsJson = JsonSerializer.Serialize(genuine with { Players = [..genuine.Players, genuine.Players[0]] });
await db.SaveChangesAsync();
Check(!(await ObserveLoad()).Passed,
    "A measurement with duplicate player indexes cannot inflate coverage or release");
stageRows[0].ObservationsJson = untouched;
foreach (var row in stageRows)
{
    var original = JsonSerializer.Deserialize<LoadObservation>(row.ObservationsJson)!;
    row.ObservationsJson = JsonSerializer.Serialize(original with { Players = original.Players[..^1] });
}
await db.SaveChangesAsync();
Check(!(await ObserveLoad()).Passed,
    "A healthy summary without one player's measurements cannot release");
await db.LoadSamples.Where(row => row.RunId == loadId && row.Target == targets[1]).ExecuteDeleteAsync();
Check(!(await ObserveLoad()).Passed,
    "A healthy summary without one measured stage cannot release");
db.ChangeTracker.Clear();
await Verify("LongControl", passed, (p, _) => p, holdSeconds: 60);
var longId = await db.LoadRuns.Where(row => row.RequestKey == "LongControl").Select(r => r.Id).SingleAsync();
await db.LoadSamples.Where(row => row.RunId == longId && row.Sequence >= 10 && row.Sequence <= 14).ExecuteDeleteAsync();
Check(!(await PipelineMultiplayerObservation.LoadAsync(scopes, longId, LoadFor("LongControl", baseline with { HoldSeconds = 60 }),
    UnexpectedCancellation, CancellationToken.None)).Passed, "A six-second gap blocks promotion despite over 90% raw row coverage");
await Verify("PoorTick", exceeded, (p, _) => p.Index == 0 ? p with { ServerTickRate = 1 } : p);
var fractional = await Verify("FractionalHold", passed, (p, _) => p, offset: .71);
Check(Math.Abs(fractional.AcceptedInputsPerSecond!.Value * fractional.MeasuredSeconds / fractional.Target - 900) < .0001,
    "A fractional final sample retains the last second of confirmed inputs");
var sparse = await Verify("Sparse", exceeded, Sparse);
Check(sparse is { Active: 8, CoveragePercent: 100 } && sparse.Performance!.Players.All(p => p.AcceptancePercent is > 0.55 and < 0.56),
    "Five accepted inputs out of 900 fail despite complete coverage and eight active players");
await Verify("SparseAndPoorTick", exceeded, (p, s) => Sparse(p, s) with { ServerTickRate = p.Index == 0 ? 1 : null });
await Verify("Idle", inactive, (p, _) => p with { Inputs = p.Index < 4 ? 900 : 0, Shots = p.Index < 4 ? 1 : 0 });
await Verify("StricterMinimum", inactive, Sparse, new() { MinimumInputs = 160 });
await Verify("ReportedError", exceeded, (p, s) => p with { Errors = p.Index == 3 && s > 10 ? 1 : 0 });
await Verify("JoinError", exceeded, (p, _) => p.Index == 6 ? p with { Errors = 1 } : p);
var inherited = await Verify("PriorStageError", passed, (p, _) => p, new() { AllowedErrors = 1 }, hostStartupErrors: 1);
Check(inherited.Errors == 0, "An allowed startup error counts once and still blocks automated release.");
await Verify("MissingTick", missing, (p, _) => p with { ServerTickRate = null });
await Verify("TooFewTicks", missing, (p, s) => s > 25 ? p with { ServerTickRate = null } : p);
var resourceGap = await Verify("ContiguousHostGap", missing,
    (p, s) => p.Index == 0 && s is >= 10 and <= 14 ? p with { CpuPercent = null } : p, holdSeconds: 60);
Check(resourceGap.CoveragePercent > 90 && resourceGap.Reason.Contains("gap"), "Coverage cannot hide a full blind window");
await Verify("MissingAttemptCounter", missing, (p, _) => p.Index == 1 ? p with { AttemptedInputs = null } : p);
await Verify("FrozenAttemptCounter", missing, (p, s) => p.Index == 4 && s >= 8 ? p with { AttemptedInputs = 240 } : p);
await Verify("RepeatedRTT", missing, (p, _) => p.Index == 2 ? p with { GameRttUtc = epoch } : p);
await Verify("RepeatedTelemetry", missing, (p, _) => p.Index == 0 ? p with { TelemetryUtc = epoch } : p);
await Verify("CounterReset", missing, (p, s) => p.Index == 5 && s == 15 ? p with { Inputs = 2 } : p);
await Verify("DiagnosticDrop", missing, (p, s) => p.Index == 1 && s >= 12 ? p with { DroppedEvents = 1 } : p);
await Verify("ExtremeRtt", exceeded, (p, _) => p.Index == 5 ? p with { GameRttMs = 151 } : p);
await Verify("BriefTickDip", passed, (p, s) => p.Index == 0 && s == 15 ? p with { ServerTickRate = 1 } : p);
await Verify("SustainedTickDip", exceeded, (p, s) => p.Index == 0 && s is >= 11 and <= 16 ? p with { ServerTickRate = 0 } : p);
var weak = await Verify("WeakClient", exceeded, (p, s) => p.Index == 6 ? p with { Inputs = 24 * s } : p);
Check(weak.Reason.Contains("Client 6") && weak.Reason.Contains("80%"), "Report identifies the weakest accepting client");
var lowOffered = await Verify("LowOfferedWork", exceeded, (p, s) => p.Index == 5 ? p with { Inputs = s * 10, AttemptedInputs = s * 10 } : p);
Check(lowOffered.Reason.Contains("load generator") && sparse.Reason.Contains("acceptance"), "Separate weak offered load from weak acceptance");
await Verify("LocalizedCollapse", exceeded, (p, s) => p.Index == 7 && s is >= 12 and <= 19 ? p with { Inputs = 330 } : p);
await Verify("ThresholdEquality", passed, (p, s) => p.Index == 7 ? p with { Inputs = 15 * s, AttemptedInputs = 15 * s } :
    p.Index == 0 ? p with { ServerTickRate = 45 } : p);
await Verify("LegacyLoad", passed, (p, _) => p, legacy: true);
Check(new LoadThresholds { MinimumInputsPerSecond = double.PositiveInfinity }.ValidationError() != null &&
    new LoadThresholds { MinimumAcceptancePercent = 101 }.ValidationError() != null &&
    new LoadThresholds { MinimumServerTickRate = 0 }.ValidationError() != null, "Threshold bounds");

async Task VerifySoak(string label, bool expectPass, bool legacy = false, bool spike = false)
{
    const int minutes = 20;
    var run = new SoakRun { BuildId = "fixture", ProjectId = "fixture", PlayerCount = 2, RequestKey = label,
        DurationMinutes = minutes, ElapsedSeconds = minutes * 60, State = "Finished", CleanupOutcome = "Released" };
    var samples = Enumerable.Range(0, 1 + minutes * 60).SelectMany(s => Enumerable.Range(0, 2).Select(i => new SoakSample
    {
        RunId = run.Id, PlayerIndex = i, Sequence = s, Utc = epoch.AddSeconds(s).UtcDateTime, ElapsedSeconds = s,
        PrivateBytes = 128L << 20, CpuPercent = 3, ActivityCycles = s, AcceptedInputs = 30 * s, AuthoritativeShots = s,
        Errors = 0, Disconnects = 0, DroppedEvents = 0, GameRttMs = i == 0 ? null : spike && s is >= 200 and <= 234 ? 500 : 20,
        GameRttUtc = i == 0 ? null : epoch.AddSeconds(s).UtcDateTime
    })).ToArray();
    var report = SoakReport.Build(run, samples);
    if (legacy) report = report with { PolicyVersion = 0 };
    if (spike) Check(report.Players[1].P95GameRttMs == 20 && report.Findings.Any(f =>
        f is { Metric: "Sustained RTT", PlayerIndex: 1, ElapsedSeconds: 230 }), "Overall p95 cannot hide a sustained RTT breach");
    run.ReportJson = JsonSerializer.Serialize(report);
    run.Verdict = report.Verdict;
    db.SoakRuns.Add(run);
    db.SoakParticipants.AddRange(Enumerable.Range(0, run.PlayerCount).Select(i =>
        new SoakParticipant { RunId = run.Id, PlayerIndex = i, InstanceId = $"fixture-{i}", CleanupOutcome = "Exited" }));
    db.SoakSamples.AddRange(samples);
    await db.SaveChangesAsync();
    var request = new SoakRequest(label, run.BuildId, 2, minutes, run.Seed, SoakThresholds.Default);
    var outcome = await PipelineMultiplayerObservation.SoakAsync(scopes, run.Id, request, UnexpectedCancellation, CancellationToken.None);
    Check(outcome.Passed == expectPass && report.HasPerformanceEvidence() == expectPass, label);
    Console.WriteLine($"{label,-26} {run.Verdict,-23} pipeline={outcome.Passed}");
    db.ChangeTracker.Clear();
}

await VerifySoak("SoakControl", true);
var soakId = await db.SoakRuns.Where(row => row.RequestKey == "SoakControl").Select(r => r.Id).SingleAsync();
var soakRequest = new SoakRequest("SoakControl", "fixture", 2, 20, 0, SoakThresholds.Default);
Task<PipelineActionResult> ObserveSoak(SoakRequest? request = null) =>
    PipelineMultiplayerObservation.SoakAsync(scopes, soakId, request ?? soakRequest, UnexpectedCancellation, CancellationToken.None);
Check(!(await ObserveSoak(soakRequest with { Thresholds = SoakThresholds.Default with { CpuPercent = 95 } })).Passed,
    "The exact soak thresholds belong to the requested gate");
Check(!(await ObserveSoak(soakRequest with { DurationMinutes = 10 })).Passed, "A different soak duration cannot qualify");
var clientSamples = db.SoakSamples.Where(row => row.RunId == soakId && row.PlayerIndex == 1);
var oneSample = clientSamples.Where(row => row.Sequence == 100);
await oneSample.ExecuteUpdateAsync(set => set.SetProperty(row => row.Errors, 1));
Check(!(await ObserveSoak()).Passed, "A raw Unity error blocks promotion despite a clean cached summary");
await oneSample.ExecuteUpdateAsync(set => set.SetProperty(row => row.Errors, 0));
await clientSamples.ExecuteUpdateAsync(set => set.SetProperty(row => row.GameRttMs, (double?)null));
Check(!(await ObserveSoak()).Passed, "Raw samples without RTT cannot qualify by row count");
await clientSamples.ExecuteUpdateAsync(set => set.SetProperty(row => row.GameRttMs, 20d).SetProperty(row => row.AcceptedInputs, 0L));
Check(!(await ObserveSoak()).Passed, "A frozen soak player cannot qualify by row count");
await clientSamples.ExecuteUpdateAsync(set => set.SetProperty(row => row.AcceptedInputs, row => 30L * row.Sequence));
Check((await ObserveSoak()).Passed, "Restored soak evidence qualifies");
await db.SoakSamples.Where(row => row.RunId == soakId && row.PlayerIndex == 1).ExecuteDeleteAsync();
Check(!(await ObserveSoak()).Passed,
    "A healthy soak summary cannot stand in for a player's deleted measurements");
await VerifySoak("LegacySoak", false, legacy: true);
await VerifySoak("RecoveredLatencyBreach", false, spike: true);
Console.WriteLine($"{checks} performance and pipeline decision checks passed using synthetic data.");
