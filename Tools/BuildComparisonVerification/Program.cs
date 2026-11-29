using PlaytestOps.Web.Comparisons;

var checks = 0;
var baseline = Profile("baseline", "build-a");
var candidate = Profile("candidate", "build-b");
var baseSamples = Samples(baseline, 0);
var newSamples = Samples(candidate, 1);
var reference = new ComparisonRun(baseline, baseSamples);
var compared = BuildComparison.Compare(reference, new ComparisonRun(candidate, newSamples));
Check(compared.Error is null && compared.Players.Count == 2 && compared.WindowSeconds == 10, "matched host + client");
Check(!compared.SameBuild && compared.Warnings.Count == 0, "fully matched setup");
var peak = Row(compared, "Peak private memory");
Check(peak.Baseline.Value == 109 && peak.Candidate.Value == 119 && peak.Delta == 10 && peak.Unit == "MiB", "peak private MiB");
Near(peak.RelativeDeltaPercent, 1000d / 109, "relative memory delta");
Check(Row(compared, "Peak working set").Delta == -8, "working-set decrease retains sign");
Check(Row(compared, "Post-warmup private memory growth").Baseline.Value == 7, "post-warmup memory growth");
var cpu = Row(compared, "Mean CPU");
Check(cpu.Delta == 5 && cpu.Baseline.Count == 9 && cpu.Baseline.CoveragePercent == 100 && cpu.Unit == "%", "CPU baseline sample and coverage");
Near(cpu.RelativeDeltaPercent, 25, "relative CPU delta");
Check(Row(compared, "Mean GPU").Delta == 4, "GPU delta");
Check(Row(compared, "Client p95 game RTT", 0).Delta is null, "host RTT is unavailable");
Check(Row(compared, "Client p95 game RTT", 1).Candidate.Value == 20, "fresh client p95 RTT");
var errors = Row(compared, "Unity errors");
Check(errors.Baseline.Value == 0 && errors.Candidate.Value == 2 && errors.Delta == 2 && errors.RelativeDeltaPercent is null,
    "observed zero and undefined relative change");
Check(Row(compared, "Unexpected disconnects").Delta == 0, "recorded disconnect zeros");

var repeat = candidate with { BuildId = baseline.BuildId };
Check(BuildComparison.Compare(reference, new ComparisonRun(repeat, newSamples)).SameBuild, "same-build repeat");
var altered = candidate with { PlayerCount = 3, Seed = 12, ConfiguredSeconds = 60, ElapsedSeconds = 14, GraphicsEnabled = false,
    BuildProfile = "Shipping", Hardware = candidate.Hardware! with { MachineId = "machine-b" }, Thresholds = "different", Verdict = "Failed", WarmupSeconds = 4 };
var atEnd = newSamples.Concat([new ComparisonObservation { PlayerIndex = 0, ElapsedSeconds = 11, PrivateBytes = 9999L << 20, Errors = 8 }]).ToArray();
var shorter = BuildComparison.Compare(reference, new ComparisonRun(altered, atEnd));
Check(shorter.Error == null && shorter.Players.Count == 2 && shorter.WindowSeconds == 10, "only common roles/time");
Check(Row(shorter, "Peak private memory").Delta == 10 && Row(shorter, "Unity errors").Delta == 2, "later events and peaks excluded");
Check(Row(shorter, "Post-warmup private memory growth").Baseline.Value == 5, "later of both warmups applied to both");
foreach (var warning in new[] { "Player count", "Scenario seed", "Configured duration", "Observed durations", "candidate ended",
             "Graphics mode", "Build profile", "Machine setup", "thresholds", "run outcome", "Warmup", "Only player roles" })
    Check(shorter.Warnings.Any(message => message.Contains(warning, StringComparison.OrdinalIgnoreCase)), $"flagged {warning}");
var gpu = Row(shorter, "Mean GPU");
Check(!gpu.Candidate.IsAdequate && gpu.Candidate.Reason!.Contains("disabled") && gpu.Delta is null, "headless GPU");

var historical = candidate with { Hardware = null, BuildRevision = null };
var partialHardware = candidate.Hardware! with { MachineId = "PrivateFixtureId", CpuModel = "Second CPU", GpuModels = null };
var hardwareResult = BuildComparison.Compare(reference with { Profile = baseline with { Hardware = baseline.Hardware! with { PhysicalMemoryBytes = null } } },
    new ComparisonRun(candidate with { Hardware = partialHardware }, newSamples));
Check(hardwareResult.Warnings.Contains("Machine setup differs in machine identity, CPU model."), "known differences in partial machine snapshots");
Check(hardwareResult.Warnings.Contains("Baseline machine setup is missing physical RAM.") &&
    hardwareResult.Warnings.Contains("Candidate machine setup is missing GPU models."), "separate warnings for unknown machine fields");
Check(!hardwareResult.Warnings.Any(w => w.Contains("PrivateFixtureId", StringComparison.OrdinalIgnoreCase)), "machine IDs stay out of warnings");
var partial = newSamples.Select(s => s with
{
    CpuPercent = s.ElapsedSeconds < 3 ? s.CpuPercent : null,
    WorkingSetBytes = null, GpuPercent = null,
    GameRttUtc = s.Utc.AddSeconds(-8), Disconnects = s.ElapsedSeconds < 9 ? 2 : 0, Errors = null
}).ToArray();
var missing = BuildComparison.Compare(reference, new ComparisonRun(historical, partial));
Check(missing.Warnings.Contains("Machine setup is unknown for the candidate.") && missing.Warnings.Any(w => w.Contains("sample coverage")),
    "unknown hardware and weak measurements flagged");
var missingOnBoth = BuildComparison.Compare(reference with { Profile = baseline with { Hardware = null, BuildId = "" } },
    new ComparisonRun(historical with { BuildId = "" }, partial));
Check(!missingOnBoth.SameBuild && missingOnBoth.Warnings.Contains("Machine setup is unknown for both runs.") &&
    missingOnBoth.Warnings.Contains("Build ID is unknown for both runs."), "both missing IDs cannot imply the same build or machine");
var partialCpu = Row(missing, "Mean CPU");
Check(partialCpu.Delta is null && !partialCpu.Candidate.IsAdequate && partialCpu.Candidate.Count == 2, "sparse CPU withheld");
Near(partialCpu.Candidate.CoveragePercent, 200d / 9, "sparse CPU coverage");
Check(Row(missing, "Peak working set").Candidate.Value is null && Row(missing, "Mean GPU").Candidate.Value is null, "legacy nulls unavailable");
Check(Row(missing, "Client p95 game RTT", 1).Candidate.Count == 0, "stale RTT excluded");
Check(Row(missing, "Unexpected disconnects").Candidate.Reason!.Contains("reset") && Row(missing, "Unity errors").Delta is null,
    "reset and missing counters withheld");

var burst = newSamples.Select(s => s with { ElapsedSeconds = 1 + s.ElapsedSeconds / 100 }).ToArray();
var crowded = BuildComparison.Compare(reference, new ComparisonRun(candidate, burst));
Check(Row(crowded, "Peak private memory").Candidate.CoveragePercent == 10 &&
    Row(crowded, "Peak private memory").Candidate.Count == 10 && Row(crowded, "Peak private memory").Delta is null,
    "bursty rows cannot inflate cadence coverage");
var stale = newSamples.Select(s => s.ElapsedSeconds == 5
    ? s with { GameRttUtc = s.Utc.AddSeconds(-1), GameRttMs = 9999 }
    : s).ToArray();
var rtt = Row(BuildComparison.Compare(reference, new ComparisonRun(candidate, stale)), "Client p95 game RTT", 1);
Check(rtt.Candidate.Count == 9 && rtt.Candidate.Value == 20 && rtt.Candidate.CoveragePercent == 90, "duplicate RTT source removed");
var longerBaseline = baseline with { ConfiguredSeconds = 20, ElapsedSeconds = 20 };
var longerCandidate = candidate with { ConfiguredSeconds = 20, ElapsedSeconds = 20 };
var longRtt = Samples(longerCandidate, 1).Select(s => s.ElapsedSeconds == 19 ? s with { GameRttMs = 10000 } : s).ToArray();
var longerResult = BuildComparison.Compare(new ComparisonRun(longerBaseline, Samples(longerBaseline, 0)), new ComparisonRun(longerCandidate, longRtt));
Check(Row(longerResult, "Client p95 game RTT", 1).Candidate.Value == 29, "nearest-rank p95 excludes the lone maximum among 20");

var declining = baseSamples.Select(s => s with { PrivateBytes = (long)(200 - 2 * s.ElapsedSeconds) << 20 }).ToArray();
var slowerDecline = newSamples.Select(s => s with { PrivateBytes = (long)(200 - s.ElapsedSeconds) << 20 }).ToArray();
var growth = Row(BuildComparison.Compare(new ComparisonRun(baseline, declining), new ComparisonRun(candidate, slowerDecline)),
    "Post-warmup private memory growth");
Check(growth.Baseline.Value == -14 && growth.Delta == 7 && growth.RelativeDeltaPercent == 50, "relative change from negative baseline");

var cutoff = newSamples.Select(s => s.ElapsedSeconds == 9 ? s with { Errors = null } : s).ToArray();
var cutoffResult = BuildComparison.Compare(reference, new ComparisonRun(candidate, cutoff));
Check(Row(cutoffResult, "Unity errors").Candidate.CoveragePercent == 90 && Row(cutoffResult, "Unity errors").Delta == null,
    "missing final counter withheld even with sufficient coverage");
var partialProfiles = BuildComparison.Compare(reference with { Profile = baseline with { ConfiguredSeconds = 30 } },
    new ComparisonRun(candidate with { ConfiguredSeconds = 30 }, newSamples));
Check(partialProfiles.Warnings.Count(w => w.Contains("before its configured duration")) == 2, "both truncated runs flagged");

foreach (var incompatible in new[] { candidate with { State = "Running" }, candidate with { RunId = baseline.RunId },
             candidate with { ProjectId = "other" }, candidate with { Workload = "Load" }, candidate with { Scenario = "other" },
             candidate with { ElapsedSeconds = 0 }, candidate with { SampleSeconds = double.NaN } })
{
    var rejected = BuildComparison.Compare(reference, new ComparisonRun(incompatible, newSamples));
    Check(rejected.Error is not null && rejected.Players.Count == 0, "incompatible runs yield no metrics");
}
Check(BuildComparison.Compare(reference, new ComparisonRun(candidate, [])).Error is not null, "unmeasured candidate rejected");
Check(BuildComparison.Compare(new ComparisonRun(baseline, baseSamples.Where(s => s.PlayerIndex == 0).ToArray()),
    new ComparisonRun(candidate, newSamples.Where(s => s.PlayerIndex == 1).ToArray())).Error is not null, "disjoint measured roles rejected");

// This summary-only fixture uses a metric unknown to the soak sampler, from an aligned nonzero stage window.
var summary = Stage(baseline with { Workload = "Staged load" }, 12);
var stage = Stage(candidate with { Workload = "Staged load" }, 18);
var stageDiff = BuildComparison.Compare(summary, stage);
Check(stageDiff.Error is null && stageDiff.WindowSeconds == 4 &&
    stageDiff.Players.Single().Metrics.Single().RelativeDeltaPercent == 50, "reusable stage-summary comparison");
Check(BuildComparison.Compare(summary, stage with { StartSeconds = 2 }).Error is not null, "unaligned stage summaries rejected");
var thinStage = stage with { Players = [new(0, "Server", [new("Processed requests", "requests/s", new(18, 1, 25, true, null))])] };
Check(BuildComparison.Compare(summary, thinStage).Players.Single().Metrics.Single().Delta is null, "precomputed stage must meet the coverage threshold");
Console.WriteLine($"{checks} build comparison checks passed.");

ComparisonProfile Profile(string run, string build) => new()
{
    RunId = run, ProjectId = "project", Workload = "Soak", Scenario = "arena", BuildId = build, State = "Finished",
    Verdict = "Passed", PlayerCount = 2, Seed = 4, ElapsedSeconds = 10, ConfiguredSeconds = 10, SampleSeconds = 1,
    GraphicsEnabled = true, WarmupSeconds = 2,
    Hardware = new() { MachineId = "machine-a", OperatingSystem = "Windows", CpuModel = "First CPU", LogicalProcessors = 8,
        PhysicalMemoryBytes = 16L << 30, GpuModels = "First GPU" },
    BuildTarget = "Windows", BuildProfile = "Development",
    BuildRevision = "config-v1", UnityVersion = "6000.6", Thresholds = "limits-v1"
};

static ComparisonObservation[] Samples(ComparisonProfile profile, int variant)
{
    var epoch = DateTime.UnixEpoch;
    return (from player in Enumerable.Range(0, profile.PlayerCount)
            from i in Enumerable.Range(0, (int)profile.ElapsedSeconds)
            select new ComparisonObservation
            {
                PlayerIndex = player, ElapsedSeconds = i, Utc = epoch.AddSeconds(i),
                PrivateBytes = (100L + 10 * variant + i) << 20, WorkingSetBytes = (80L - 8 * variant + i) << 20,
                CpuPercent = i == 0 ? null : 20 + 5 * variant, GpuPercent = i == 0 ? null : 10 + 4 * variant,
                GameRttMs = 10 + variant + i, GameRttUtc = epoch.AddSeconds(i), Errors = i == 9 ? 2 * variant : 0, Disconnects = 0
            }).ToArray();
}

static ComparisonWindowSummary Stage(ComparisonProfile profile, double value) =>
    new(profile, 3, 7, [new(0, "Server", [new("Processed requests", "requests/s", new(value, 4, 100, true, null))])]);

static ComparedMetric Row(ComparisonResult result, string name, int index = 0) =>
    result.Players.Single(p => p.PlayerIndex == index).Metrics.Single(m => m.Name == name);

void Near(double? actual, double expected, string context) =>
    Check(actual is { } value && Math.Abs(value - expected) < 0.000001, context);

void Check(bool condition, string context)
{
    if (!condition) throw new InvalidOperationException(context);
    checks++;
}
