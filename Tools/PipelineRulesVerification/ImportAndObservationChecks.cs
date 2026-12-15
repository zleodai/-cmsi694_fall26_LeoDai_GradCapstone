using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Loads;
using PlaytestOps.Web.Models;
using PlaytestOps.Web.Pipelines;
using PlaytestOps.Web.Soaks;

internal static class ImportAndObservationChecks
{
    public static async Task RunAsync(PipelineSettings settings)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection()
            .AddDbContext<ApplicationDbContext>(o => o.UseSqlite(connection)).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.MigrateAsync();
        await CheckImportAsync(db, settings);
        await CheckObservationAsync(services.GetRequiredService<IServiceScopeFactory>());
    }

    private static async Task CheckImportAsync(ApplicationDbContext db, PipelineSettings settings)
    {
        var b = settings.Bindings.Single();
        var repo = b.Repository.Split('@', 2);
        var key = repo[1] + "/" + repo[0];
        db.Add(new UnityProject { Id = b.ProjectId });
        var plain = new Playtest { ProjectId = b.ProjectId, UniqueName = "plain", FullName = "Suite.Plain", Mode = "EditMode", Assembly = "Tests" };
        var quoted = new Playtest { ProjectId = b.ProjectId, UniqueName = "red", FullName = "Suite.Case(\"red\")", Mode = "PlayMode", Assembly = "Tests" };
        db.AddRange(plain, quoted);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE AutomationMonitor (Id TEXT, ProjectId TEXT, ScopeId TEXT, Enabled INTEGER);
            CREATE TABLE AutomationScope (Id TEXT, ProjectId TEXT, WorkspaceBindingId TEXT, RepositoryKey TEXT, BranchKey TEXT, CursorChangesetNumber INTEGER);
            CREATE TABLE AutomationWorkspace (Id TEXT, HostId TEXT, ProjectId TEXT, RepositoryKey TEXT, RepositoryName TEXT);
            CREATE TABLE AutomationMonitorTest (MonitorId TEXT, Ordinal INTEGER, Mode TEXT, PlaytestId INTEGER, UniqueName TEXT, Assembly TEXT);
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO AutomationWorkspace VALUES ({b.Id}, {Environment.MachineName}, {b.ProjectId}, {key}, {repo[0]});
            INSERT INTO AutomationScope VALUES ('scope', {b.ProjectId}, {b.Id}, {key}, {b.Branches[0]}, 17);
            INSERT INTO AutomationMonitor VALUES ('good', {b.ProjectId}, 'scope', 1), ('mixed', {b.ProjectId}, 'scope', 1), ('upgrade', {b.ProjectId}, 'scope', 1);
            INSERT INTO AutomationMonitorTest VALUES ('good', 0, 'EditMode', {plain.Id}, 'plain', 'Tests'),
                ('mixed', 0, 'EditMode', {plain.Id}, 'plain', 'Tests'), ('mixed', 1, 'PlayMode', {quoted.Id}, 'red', 'Tests'),
                ('upgrade', 0, 'PlayMode', {quoted.Id}, 'red', 'Tests');
            """);
        db.Add(new PipelineRuleRecord { Id = "legacy-upgrade", Name = "Earlier import", BindingId = b.Id,
            BindingIdentity = PipelineSettings.Identity(b), Branch = b.Branches[0], Cursor = 18, Enabled = true,
            Plan = JsonSerializer.Serialize(new[] { new PipelineStep("PlayMode", Filter: quoted.FullName) }) });
        await db.SaveChangesAsync();
        await LegacyMonitorImport.ImportAsync(db, settings, default);
        db.ChangeTracker.Clear();
        var rules = await db.Set<PipelineRuleRecord>().ToDictionaryAsync(r => r.Id);
        var good = rules["legacy-good"];
        Require(good.Enabled && good.Cursor == 17 && good.ReadPlan() is [{ Filter: "Suite.Plain" }], "Valid legacy selection imports.");
        foreach (var id in new[] { "legacy-mixed", "legacy-upgrade" })
        {
            var blocked = rules[id];
            Require(!blocked.Enabled && blocked.ReadPlan().Length == 0 && blocked.ScanError?.Contains("selection") == true,
                "Incomplete test selection is visibly blocked for " + id);
        }
        Require(rules["legacy-upgrade"].Cursor == 18, "Repair preserves the existing cursor.");
        var repaired = rules["legacy-mixed"];
        repaired.Enabled = true;
        repaired.Plan = good.Plan;
        repaired.ScanError = null;
        await db.SaveChangesAsync();
        await LegacyMonitorImport.ImportAsync(db, settings, default);
        db.ChangeTracker.Clear();
        Require((await db.Set<PipelineRuleRecord>().SingleAsync(r => r.Id == repaired.Id)).Enabled &&
            await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM AutomationMonitorTest").SingleAsync() == 4,
            "A second import preserves the operator's correction and the historical selections.");
    }

    private static async Task CheckObservationAsync(IServiceScopeFactory scopes)
    {
        foreach (var kind in new[] { "Load", "Soak" })
        {
            var runId = Guid.NewGuid().ToString("N");
            var cancelling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<bool> CancelAndWait(string id, CancellationToken token)
            {
                Require(id == runId && !token.IsCancellationRequested, kind + " cancels only the admitted run.");
                cancelling.SetResult();
                await cleanup.Task.WaitAsync(token);
                return true;
            }
            var load = new LoadRequest("", "", [4], 5, 0, 4, 1, 39, new());
            var soak = new SoakRequest("", "", 2, 10, 0, new() { SampleSeconds = 5 });
            Task<PipelineActionResult> Observe(Func<string, CancellationToken, Task<bool>> cancel, CancellationToken ct) =>
                kind == "Load" ? PipelineMultiplayerObservation.LoadAsync(scopes, runId, load, cancel, ct)
                               : PipelineMultiplayerObservation.SoakAsync(scopes, runId, soak, cancel, ct);
            // Simulate a lost admitted row: SingleAsync fails before any terminal state is observed.
            var observation = Observe(CancelAndWait, default);
            try
            {
                await cancelling.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Require(!observation.IsCompleted, kind + " waits for its cleanup worker after a database observation failure.");
            }
            finally { cleanup.TrySetResult(); }
            var result = await observation;
            Require(!result.Passed && result.Message.Contains("Sequence contains no elements") && result.ReportUrl == $"/{kind}s?id={runId}",
                kind + " preserves the original observation error and report.");
            var failedCleanup = await Observe((_, _) => throw new IOException("fixture cleanup error"), default);
            Require(failedCleanup.Message.Contains("fixture cleanup error") && failedCleanup.Message.Contains("Sequence contains no elements"),
                kind + " reports a second cleanup error alongside the original.");
            using var timedOut = new CancellationTokenSource();
            timedOut.Cancel();
            bool requested = false;
            var cancelled = await Observe((id, token) => Task.FromResult(requested = id == runId && !token.IsCancellationRequested), timedOut.Token);
            Require(requested && !cancelled.Passed && cancelled.ReportUrl == result.ReportUrl,
                kind + " can clean up after the observation token expires.");
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            if (kind == "Load")
                db.Add(new LoadRun { Id = runId, State = "Finished", CleanupOutcome = "Released", Verdict = "Passed",
                    ReportJson = """{"Stages":[{"Target":4,"Verdict":"Passed","Errors":0}]}""" });
            else
                db.Add(new SoakRun { Id = runId, State = "Finished", CleanupOutcome = "Released", Verdict = "Passed",
                    ElapsedSeconds = 600, ReportJson = """{"Players":[{"Errors":0},{"Errors":0}]}""" });
            await db.SaveChangesAsync();
            bool calledAfterRelease = false;
            var legacy = await Observe((_, _) => Task.FromResult(calledAfterRelease = true), default);
            Require(!legacy.Passed && !calledAfterRelease && legacy.ReportUrl == result.ReportUrl,
                kind + " rejects a legacy pass without cancelling released players.");

            if (kind == "Load") AddLoadEvidence(db, await db.LoadRuns.SingleAsync(row => row.Id == runId));
            else AddSoakEvidence(db, await db.SoakRuns.SingleAsync(row => row.Id == runId));
            await db.SaveChangesAsync();
            var passed = await Observe((_, _) => Task.FromResult(calledAfterRelease = true), default);
            Require(passed.Passed && !calledAfterRelease && passed.ReportUrl == result.ReportUrl,
                kind + " accepts a completed report without cancelling released players.");
        }
    }

    private static void AddLoadEvidence(ApplicationDbContext db, LoadRun run)
    {
        var config = new LoadConfiguration([4], 5, 0, 4, 1, 39, new(), false);
        run.ConfigurationJson = JsonSerializer.Serialize(config);
        var measure = new LoadStageMeasurement(LoadMeasurement.EmptyReport(config).Stages.Single(), config);
        for (int second = 0; second <= config.HoldSeconds; second++)
        {
            var time = DateTimeOffset.UnixEpoch.AddSeconds(second);
            var players = Enumerable.Range(0, 4).Select(index => new LoadPlayerObservation(index, $"player-{index}",
                index + 100, true, 1, 128L << 20, 128L << 20, 30 * second, second, 0, 0, index == 0 ? null : 20,
                time, [], 0, 30 * second, index == 0 ? 60 : null, null) { TelemetryUtc = time }).ToArray();
            var observation = new LoadObservation(4, 4, true, null, players);
            measure.Add(observation, second);
            db.LoadSamples.Add(new LoadSample { RunId = run.Id, Sequence = second, Target = 4, Phase = "Measuring",
                ElapsedSeconds = second, Utc = time.UtcDateTime, ObservationsJson = JsonSerializer.Serialize(observation) });
        }
        run.ReportJson = JsonSerializer.Serialize(new LoadReport(4, 4, 4, null,
            [measure.Evaluate(config.HoldSeconds, true) with { MeasurementStartedUtc = DateTime.UnixEpoch }], []));
    }

    private static void AddSoakEvidence(ApplicationDbContext db, SoakRun run)
    {
        run.PlayerCount = 2;
        run.DurationMinutes = 10;
        run.ThresholdsJson = new SoakThresholds { SampleSeconds = 5 }.ToJson();
        var samples = new List<SoakSample>();
        for (var index = 0; index < run.PlayerCount; index++)
        {
            db.SoakParticipants.Add(new SoakParticipant { RunId = run.Id, PlayerIndex = index,
                InstanceId = $"player-{index}", CleanupOutcome = "Exited" });
            for (int second = 0; second <= run.ElapsedSeconds; second += 5)
            {
                var time = DateTime.UnixEpoch.AddSeconds(second);
                samples.Add(new SoakSample { RunId = run.Id, PlayerIndex = index, Sequence = second / 5,
                    Utc = time, ElapsedSeconds = second, PrivateBytes = 128L << 20, CpuPercent = 1, ActivityCycles = second,
                    AcceptedInputs = 30 * second, AuthoritativeShots = second, Errors = 0, Disconnects = 0, DroppedEvents = 0,
                    GameRttMs = index == 0 ? null : 20, GameRttUtc = index == 0 ? null : time });
            }
        }
        db.SoakSamples.AddRange(samples);
        run.ReportJson = JsonSerializer.Serialize(SoakReport.Build(run, samples));
    }

    private static void Require(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        Console.WriteLine("PASS " + description);
    }
}
