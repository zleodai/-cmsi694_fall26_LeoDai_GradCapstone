using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Soaks;
using PlaytestOps.Web.Streaming;

namespace PlaytestOps.Web.Loads;

internal sealed class LoadMeasurement(ApplicationDbContext db, LoadRun run, LoadConfiguration config,
    StreamingSupervisor supervisor)
{
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly LoadStageResult[] stages = EmptyReport(config).Stages;
    private readonly Dictionary<int, LoadParticipantResult> participants = [];
    private readonly Dictionary<int, (double Seconds, double Elapsed)> cpu = [];
    private readonly Dictionary<int, long> logSequences = [];
    private int[] priorErrors = [];
    private int stageIndex;
    private int sequence;
    private int highestConnected;
    private int highestSustained;

    public static LoadReport EmptyReport(LoadConfiguration configuration) => new(0, 0, 0, null,
        configuration.Targets.Select(target => new LoadStageResult(target, "Waiting", 0, 0, 0, 0,
            null, null, null, 0, "Unreached", "")).ToArray(), []);

    public async Task RunAsync(string origin, CancellationToken ct)
    {
        var firstCount = Math.Min(config.Targets[0], Math.Max(2, config.JoinBatchSize));
        await ChangePhaseAsync("Joining", ct);
        CheckMachineHeadroom();
        var launch = await supervisor.StartLoadAsync(run.Id, run.BuildId, firstCount, config.Targets[^1],
            config.Seed, origin, ct, config.GraphicsEnabled);
        if (launch.Error is not null) throw new LoadLimitException(launch.Error, "Launch or configuration");
        await WaitForBatchAsync(ct);

        run.State = "Running";
        run.StartedUtc = DateTime.UtcNow;
        var launched = firstCount;
        for (stageIndex = 0; stageIndex < stages.Length; stageIndex++)
        {
            var target = stages[stageIndex].Target;
            await ChangePhaseAsync("Joining", ct);
            while (launched < target)
            {
                await ObserveForAsync(config.JoinIntervalSeconds, ct);
                CheckMachineHeadroom();
                var next = launched + Math.Min(config.JoinBatchSize, target - launched);
                var added = await supervisor.AddLoadPlayersAsync(run.Id, next, ct);
                if (added.Error is not null) throw new LoadLimitException(added.Error, "Launch or configuration");
                await WaitForBatchAsync(ct);
                launched = next;
            }

            await ChangePhaseAsync("Settling", ct);
            await ObserveForAsync(config.SettleSeconds, ct);
            await MeasureStageAsync(ct);
        }

        var blocked = stages.FirstOrDefault(stage => stage.Verdict is "Threshold exceeded" or "Workload not achieved")
            ?? stages.FirstOrDefault(stage => stage.Verdict != "Passed");
        run.Verdict = blocked is null ? "Passed" : blocked.Verdict == "Insufficient data" ? "Inconclusive" : "Failed";
        run.StopReason = blocked is null
            ? "All planned stages met the configured limits."
            : $"{blocked.Target} players · {blocked.Reason}";
        if (blocked != null) run.LimitSource = "Undetermined on a shared machine";
    }

    private static void CheckMachineHeadroom()
    {
        if (LoadMachineMemory.Read() is { AvailableCommitBytes: < 512L * 1024 * 1024 } memory)
            throw new LoadLimitException($"The local machine has {memory.AvailableCommitBytes / (1024 * 1024)} MiB of available commit. " +
                "The next client batch requires a 512 MiB reserve.", "Shared-machine admission limit");
    }

    private async Task WaitForBatchAsync(CancellationToken ct)
    {
        var waiting = Stopwatch.StartNew();
        while (true)
        {
            await ObserveAsync(ct);
            if (supervisor.BeginLoadActivity(run.Id)) return;
            if (waiting.Elapsed.TotalSeconds >= 120)
                throw new LoadLimitException("The server did not confirm the next batch within 120 seconds.", "Undetermined on a shared machine");
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    private async Task ObserveForAsync(int seconds, CancellationToken ct)
    {
        var waiting = Stopwatch.StartNew();
        while (waiting.Elapsed.TotalSeconds < seconds)
        {
            await ObserveAsync(ct);
            var remaining = seconds - waiting.Elapsed.TotalSeconds;
            if (remaining > 0) await Task.Delay(TimeSpan.FromSeconds(Math.Min(1, remaining)), ct);
        }
    }

    private async Task MeasureStageAsync(CancellationToken ct)
    {
        await ChangePhaseAsync("Measuring", ct);
        var measurement = new LoadStageMeasurement(stages[stageIndex], config, priorErrors);
        var start = clock.Elapsed.TotalSeconds;
        var startUtc = DateTime.UtcNow;
        double elapsed;
        while (true)
        {
            var sweepStarted = clock.Elapsed.TotalSeconds - start;
            // Attribute the observation to its capture time, excluding writes to SQLite.
            var (observation, capturedAt) = await ObserveAsync(ct);
            elapsed = capturedAt - start;
            measurement.Add(observation, elapsed);
            stages[stageIndex] = measurement.Evaluate(elapsed, complete: false) with { MeasurementStartedUtc = startUtc };
            await PersistAsync(ct);
            if (elapsed >= config.HoldSeconds) break;
            var remaining = SampleDelaySeconds(sweepStarted, clock.Elapsed.TotalSeconds - start, config.HoldSeconds);
            if (remaining > 0) await Task.Delay((int)Math.Ceiling(remaining * 1000), ct);
        }

        var result = measurement.Evaluate(elapsed, complete: true) with { MeasurementStartedUtc = startUtc };
        priorErrors = measurement.CumulativeErrors;
        stages[stageIndex] = result;
        if (result.Verdict is "Passed" or "Threshold exceeded") highestSustained = result.Target;
        await PersistAsync(ct);
    }

    // Schedule from the start of this sweep. A slow sweep that crosses a second
    // boundary must not incur another full second of idle time. Actual capture
    // timestamps still determine coverage, and missed samples are never backfilled.
    internal static double SampleDelaySeconds(double started, double finished, int holdSeconds) =>
        Math.Max(0, Math.Min(holdSeconds, Math.Floor(started) + 1) - finished);

    private async Task<(LoadObservation Observation, double CapturedAt)> ObserveAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var group = supervisor.ReadLoad(run.Id)
            ?? throw new InvalidOperationException("The owned load group is unavailable.");
        var now = DateTime.UtcNow;
        var elapsed = clock.Elapsed.TotalSeconds;
        TrackPlayers(group);
        var serverCount = group.Participants.FirstOrDefault(p => p.Index == 0)?.Telemetry?.PlayerCount;
        var connected = serverCount ?? 0;
        var players = group.Participants.Select(player => ObservePlayer(player, now, elapsed)).ToArray();
        var ready = players.Count(p => p.Ready);
        highestConnected = Math.Max(highestConnected, connected);
        var stage = stages[stageIndex];
        stages[stageIndex] = stage with { Connected = serverCount ?? stage.Connected, Active = stage.Phase == "Measuring" ? stage.Active : 0 };
        var rosterObserved = serverCount.HasValue;
        var observation = new LoadObservation(connected, ready, rosterObserved, LoadMachineMemory.Read(), players);
        var sample = new LoadSample { RunId = run.Id, Sequence = ++sequence, Target = stage.Target, Phase = stage.Phase,
            Utc = now, ElapsedSeconds = elapsed, ObservationsJson = JsonSerializer.Serialize(observation) };
        db.LoadSamples.Add(sample);
        await PersistAsync(ct);
        db.Entry(sample).State = EntityState.Detached;
        if (group.Failure is { Length: > 0 } failure) throw new InvalidOperationException(failure);
        var lost = group.Participants.FirstOrDefault(p => p.Exited && p.ProcessId.HasValue || p.Telemetry?.Disconnects > 0);
        if (lost is not null)
            throw new InvalidOperationException($"Player {lost.Index + 1} left during {stage.Phase.ToLowerInvariant()} (exit code {lost.ExitCode?.ToString() ?? "unavailable"}).");
        return (observation, elapsed);
    }

    private LoadPlayerObservation ObservePlayer(SoakPlayerSnapshot player, DateTime now, double elapsed)
    {
        double? cpuPercent = null;
        if (player.TotalCpuSeconds is double seconds)
        {
            if (cpu.TryGetValue(player.Index, out var previous) && elapsed > previous.Elapsed && seconds >= previous.Seconds)
                cpuPercent = Math.Clamp(100 * (seconds - previous.Seconds) /
                    ((elapsed - previous.Elapsed) * config.LogicalProcessors), 0, 100);
            cpu[player.Index] = (seconds, elapsed);
        }
        var game = player.Telemetry;
        var ready = game is { Ready: true, Connected: true } && !player.Exited;
        var seen = logSequences.GetValueOrDefault(player.Index);
        var logs = player.Logs?.Where(entry => entry.Sequence > seen).OrderBy(entry => entry.Sequence).ToArray() ?? [];
        if (logs.Length > 0) logSequences[player.Index] = logs[^1].Sequence;
        var captured = logs.Where(entry => !entry.Level.Equals("debug", StringComparison.OrdinalIgnoreCase))
            .TakeLast(16).Select(entry => new LoadLog(entry.Sequence, entry.Utc, entry.Level,
                SoakPlayerLogCapture.Sanitize(entry.Message))).ToArray();
        return new(player.Index, player.InstanceId, player.ProcessId, ready, cpuPercent, player.PrivateBytes,
            player.WorkingSetBytes, game?.AcceptedInputs, game?.Shots, game?.Errors, game?.DroppedEvents,
            player.Index > 0 && game?.RttUtc is { } source && (now - source.UtcDateTime).TotalSeconds is >= -1 and <= 3
                ? game.RttMs : null, game?.RttUtc, captured, Math.Max(0, logs.Length - captured.Length),
            game?.AttemptedInputs, game?.ServerTickRate, game?.ServerNetworkUpdateMs) { TelemetryUtc = game?.Utc };
    }

    private void TrackPlayers(SoakGroupSnapshot group)
    {
        foreach (var player in group.Participants)
        {
            var cleanup = player.Exited && player.ProcessId.HasValue ? "Exited" : player.ProcessId.HasValue ? "Running" : "Never launched";
            participants[player.Index] = new(player.Index, player.InstanceId, player.Role, player.ProcessId, player.ExitCode, cleanup)
            { ProcessStartedUtc = player.ProcessStartedUtc?.UtcDateTime };
        }
    }

    private async Task ChangePhaseAsync(string phase, CancellationToken ct)
    {
        stages[stageIndex] = stages[stageIndex] with { Phase = phase, Verdict = "In progress" };
        await PersistAsync(ct);
    }

    private async Task PersistAsync(CancellationToken ct)
    {
        SaveReport();
        await db.SaveChangesAsync(ct);
    }

    public void SaveReport()
    {
        if (run.State is "CleaningUp" or "Finished" && stageIndex < stages.Length && stages[stageIndex].Verdict == "In progress")
            stages[stageIndex] = stages[stageIndex] with { Phase = "Stopped", Verdict = run.Verdict == "Failed" ? "Workload not achieved" : run.Verdict,
                Reason = run.StopReason };
        var report = new LoadReport(highestConnected, highestSustained,
            stages.Where(stage => stage.Verdict == "Passed").Select(stage => stage.Target).DefaultIfEmpty().Max(),
            stages.FirstOrDefault(stage => stage.Verdict is "Threshold exceeded" or "Workload not achieved")?.Target,
            stages, participants.Values.OrderBy(player => player.Index).ToArray());
        run.ReportJson = JsonSerializer.Serialize(report);
    }

    public async Task SaveCleanupAsync(SoakGroupSnapshot? stopped)
    {
        if (stopped is not null) TrackPlayers(stopped);
        var released = stopped?.ResourcesReleased ?? participants.Values.All(player => player.ProcessId is null);
        var complete = released && participants.Values.All(player => player.Cleanup != "Running");
        run.State = complete ? "Finished" : "CleaningUp";
        run.CleanupOutcome = complete ? (participants.Count == 0 ? "No processes launched" : "Released") : "Pending";
        run.FinishedUtc = complete ? DateTime.UtcNow : null;
        await PersistAsync(CancellationToken.None);
    }
}

internal sealed record LoadObservation(int Connected, int Ready, bool RosterObserved, LoadMachineMemory? Machine, LoadPlayerObservation[] Players);

internal sealed record LoadPlayerObservation(int Index, string InstanceId, int? ProcessId, bool Ready, double? CpuPercent,
    long? PrivateBytes, long? WorkingSetBytes, long? Inputs, long? Shots, int? Errors, int? DroppedEvents,
    double? GameRttMs, DateTimeOffset? GameRttUtc, LoadLog[] Logs, int OmittedLogs,
    int? AttemptedInputs, int? ServerTickRate, double? ServerNetworkUpdateMs)
{
    public DateTimeOffset? TelemetryUtc { get; init; }
}

internal sealed record LoadLog(long Sequence, DateTimeOffset Utc, string Level, string Message);
