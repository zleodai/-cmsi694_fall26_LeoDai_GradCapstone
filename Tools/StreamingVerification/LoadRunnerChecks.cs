using System.Diagnostics;
using System.Text.Json;
using PlaytestOps.Web.Loads;
using PlaytestOps.Web.Streaming;

internal static class LoadRunnerChecks
{
    public static void VerifyStageCoverage(Action<bool, string> check)
    {
        const int target = 64;
        const int holdSeconds = 25;
        var config = new LoadConfiguration([target], holdSeconds, 5, 8, 1, 39, new(), false);
        var stage = LoadMeasurement.EmptyReport(config).Stages[0];
        var scatteredGaps = new LoadStageMeasurement(stage, config);
        var concentratedGaps = new LoadStageMeasurement(stage, config);
        var shortRoster = new LoadStageMeasurement(stage, config);
        for (var second = 0; second <= holdSeconds; second++)
        {
            scatteredGaps.Add(CoverageObservation(target, second, second is >= 5 and < 9 ? second : null), second);
            concentratedGaps.Add(CoverageObservation(target, second, second is >= 5 and < 9 ? 7 : null), second);
            shortRoster.Add(CoverageObservation(target, second, null) with { Connected = second == 5 ? target - 1 : target }, second);
        }
        check(scatteredGaps.Evaluate(holdSeconds, true) is { Verdict: "Passed", CoveragePercent: 96.2 },
            "scattered gaps across a 64-player stage are evaluated against each player's own coverage");
        check(concentratedGaps.Evaluate(holdSeconds, true).Verdict == "Insufficient data",
            "a single under-observed client still prevents a load stage from passing");
        check(shortRoster.Evaluate(holdSeconds, true).Verdict == "Workload not achieved",
            "a confirmed server roster drop prevents a load stage from passing");
    }

    private static LoadObservation CoverageObservation(int target, int second, int? missing)
    {
        var players = Enumerable.Range(0, target).Select(index =>
        {
            var observed = index != missing;
            return new LoadPlayerObservation(index, $"instance-{index}", index + 100, observed, 1, 1024, 1024,
                observed ? second * 30L : null, observed ? second : null, observed ? 0 : null, 0,
                observed && index > 0 ? 35 : null, DateTimeOffset.UnixEpoch.AddSeconds(second), [], 0,
                observed ? second * 30 : null, index == 0 ? 60 : null, index == 0 ? 1 : null);
        }).ToArray();
        return new(target, players.Count(player => player.Ready), true, null, players);
    }

    public static async Task VerifyGroup(StreamingSupervisor supervisor, string build, string origin, string scratch,
        Action<bool, string> check)
    {
        var runId = Guid.NewGuid().ToString("N");
        var rejected = await supervisor.StartLoadAsync(runId, build, 4, 65, 17, origin, CancellationToken.None);
        check(rejected.StatusCode == 400 && !supervisor.IsBuildInUse(build),
            "load peak above the approved build capability is rejected before launching");

        var started = await supervisor.StartLoadAsync(runId, build, 4, 64, 17, origin, CancellationToken.None);
        check(started.Error is null && started.State?.GroupId == runId,
            "a 64-player planned peak is accepted with an initial four-process fixture stage");
        try
        {
            await Until(() => supervisor.Snapshots() is { Count: 4 } players && players.All(player => player.GameReady));
            var original = supervisor.ReadLoad(runId) ?? throw new InvalidOperationException("Missing planned load group.");
            check(original.Participants.Count == 4 && supervisor.ReadSoak(runId) is null && supervisor.LatencySnapshot() is null,
                "load starts only the initial cohort and cannot be read or shaped as a soak or interactive stream");
            check((await supervisor.AddLoadPlayersAsync(runId, 8, CancellationToken.None)).StatusCode == 409,
                "no new batch is admitted before initial readiness and activity release");
            check((await supervisor.StopGroupAsync(CancellationToken.None)).StatusCode == 409,
                "interactive streaming cannot stop an owned load run");

            await WriteTelemetry(supervisor, runId, scratch, 3);
            check(!supervisor.BeginLoadActivity(runId), "load activity requires a matching host-authoritative player count");
            await WriteTelemetry(supervisor, runId, scratch, 4);
            await Until(() => supervisor.BeginLoadActivity(runId));
            check(supervisor.BeginLoadActivity(runId), "the initial cohort opens its activity barrier");

            check((await supervisor.AddLoadPlayersAsync(runId, 8, CancellationToken.None)).Error is null,
                "the load runner schedules later clients on the continuing group");
            check((await supervisor.AddLoadPlayersAsync(runId, 9, CancellationToken.None)).StatusCode == 409,
                "a further batch waits for the previous cohort's release");
            await Until(() => supervisor.Snapshots() is { Count: 8 } players && players.All(player => player.GameReady));
            var ramped = supervisor.ReadLoad(runId)!;
            check(ramped.Participants.Take(4).Select(player => (player.InstanceId, player.ProcessId))
                .SequenceEqual(original.Participants.Select(player => (player.InstanceId, player.ProcessId))) &&
                ramped.Participants.Select(player => player.InstanceId).Distinct().Count() == 8,
                "the host and three incumbents keep their instances and process IDs while newcomers join");

            var states = supervisor.Snapshots();
            var receipts = states.Select(player => ReadLaunch(scratch, runId, player)).ToArray();
            check(receipts.Select(receipt => receipt.GetProperty("port").GetInt32()).Distinct().Count() == 1 &&
                receipts.All(receipt => receipt.GetProperty("playerCount").GetInt32() == 64 &&
                    receipt.GetProperty("initialPlayerCount").GetInt32() == 4),
                "all fixture clients receive the same direct KCP server port and separate peak and initial targets");
            check(!File.Exists(Path.Combine(PlayerStorage(scratch, runId, states[7]), "soak-start")),
                "newcomer activity remains held until the new cohort reaches gameplay");
            await WriteTelemetry(supervisor, runId, scratch, 8);
            check(supervisor.BeginLoadActivity(runId) && supervisor.BeginLoadActivity(runId),
                "later cohort activity release is idempotent");

            await File.WriteAllTextAsync(Path.Combine(PlayerStorage(scratch, runId, states[7]), "exit-now"), "exit");
            await Until(() => supervisor.ReadLoad(runId)?.Participants.All(player => player.Exited) == true);
            check(supervisor.IsBuildInUse(build), "an unexpected new-client exit keeps the group pinned for the report");
        }
        finally
        {
            var receipt = await supervisor.StopLoadAsync(runId, CancellationToken.None);
            check(receipt is { ResourcesReleased: true, Failure: not null } && receipt.Participants.Count == 8 &&
                receipt.Participants.All(player => player.Exited) && !supervisor.IsBuildInUse(build),
                "final cleanup includes every staged process and releases the build pin");
        }
    }

    private static async Task WriteTelemetry(StreamingSupervisor supervisor, string runId, string scratch, int hostCount)
    {
        foreach (var player in supervisor.Snapshots())
        {
            var sample = JsonSerializer.Serialize(new
            {
                groupId = runId, sessionId = player.SessionId, instanceId = player.InstanceId, utc = DateTimeOffset.UtcNow,
                ready = true, connected = true, playerCount = hostCount, cycles = 1, acceptedInputs = 5, shots = 1,
                errors = 0, disconnects = 0, hasRtt = false
            });
            await File.WriteAllTextAsync(Path.Combine(PlayerStorage(scratch, runId, player), "soak-state.json"), sample);
        }
    }

    private static JsonElement ReadLaunch(string scratch, string runId, StreamingState player)
    {
        using var receipt = JsonDocument.Parse(File.ReadAllText(Path.Combine(PlayerStorage(scratch, runId, player), "fixture.json")));
        return receipt.RootElement.Clone();
    }

    private static string PlayerStorage(string scratch, string runId, StreamingState player) =>
        Path.Combine(scratch, "App_Data", "Streaming", runId, player.InstanceId!);

    private static async Task Until(Func<bool> ready)
    {
        var timer = Stopwatch.StartNew();
        while (!ready())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException("Waiting for a staged fixture player timed out.");
            await Task.Delay(30);
        }
    }
}
