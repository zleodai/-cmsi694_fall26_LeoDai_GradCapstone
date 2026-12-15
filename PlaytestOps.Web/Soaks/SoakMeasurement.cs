using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Streaming;

namespace PlaytestOps.Web.Soaks;

// One instance per admitted group. Only its coordinator worker writes these rows.
internal sealed class SoakMeasurement(ApplicationDbContext db, SoakRun run, StreamingSupervisor supervisor)
{
    private readonly Dictionary<int, SoakParticipant> roster = [];
    private readonly Dictionary<int, (double Cpu, double Time)> previousCpu = [];
    private readonly Dictionary<int, DateTimeOffset> lastRtt = [];
    private readonly Dictionary<int, DateTimeOffset> lastTelemetry = [];
    private readonly Dictionary<int, (int Errors, int Disconnects)> counts = [];
    private readonly SoakPlayerLogCapture logCapture = new();
    private int sequence, eventSequence;

    public async Task MeasureAsync(CancellationToken ct)
    {
        var thresholds = SoakThresholds.FromJson(run.ThresholdsJson);
        var startup = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var group = Snapshot();
            TrackPlayers(group);
            logCapture.Read(db, run, group);
            await db.SaveChangesAsync(ct);
            DetachSavedObservations();
            EnsureHealthy(group);
            if (supervisor.BeginSoakActivity(run.Id)) break;
            if (startup.Elapsed > TimeSpan.FromSeconds(110))
                throw new InvalidOperationException("Timed out waiting for all players to join the gameplay scene.");
            await Task.Delay(500, ct);
        }

        var clock = Stopwatch.StartNew();
        run.StartedUtc = DateTime.UtcNow;
        run.State = "Running";
        AddEvent("Started", "All players reached gameplay. Activity and measurement started.");
        var duration = TimeSpan.FromMinutes(run.DurationMinutes);
        var interval = TimeSpan.FromSeconds(thresholds.SampleSeconds);
        var next = TimeSpan.Zero;
        using var gpu = run.GraphicsEnabled ? WindowsGpuSampler.TryOpen(roster.Values) : null;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var group = Snapshot();
                run.ElapsedSeconds = clock.Elapsed.TotalSeconds;
                TrackPlayers(group);
                gpu?.Collect();
                foreach (var player in group.Participants) Record(player, player.Exited ? null : gpu?.Utilization(player.ProcessId));
                logCapture.Read(db, run, group);
                sequence++;
                await db.SaveChangesAsync(ct);
                DetachSavedObservations();
                EnsureHealthy(group);
                if (clock.Elapsed >= duration) break;
                next += interval;
                while (next <= clock.Elapsed) next += interval;
                var scheduled = next < duration ? next : duration;
                while (clock.Elapsed < scheduled)
                    await Task.Delay(Math.Max(1, (int)Math.Ceiling((scheduled - clock.Elapsed).TotalMilliseconds)), ct);
            }
            run.StopReason = "Requested duration reached.";
        }
        finally { run.ElapsedSeconds = clock.Elapsed.TotalSeconds; }
    }

    private SoakGroupSnapshot Snapshot() => supervisor.ReadSoak(run.Id)
        ?? throw new InvalidOperationException("The owned soak group is unavailable.");

    private static void EnsureHealthy(SoakGroupSnapshot group)
    {
        if (!string.IsNullOrEmpty(group.Failure)) throw new InvalidOperationException(group.Failure);
        var lost = group.Participants.FirstOrDefault(p => p.Exited && p.ProcessId.HasValue);
        if (lost is not null) throw new InvalidOperationException($"Player {lost.Index + 1} exited early (code {lost.ExitCode}).");
        var disconnected = group.Participants.FirstOrDefault(p => p.Telemetry is { Disconnects: > 0 });
        if (disconnected?.Telemetry is { } game)
            throw new InvalidOperationException(SoakPlayerLogCapture.Sanitize(
                game.LastDisconnect ?? $"Player {disconnected.Index + 1} reported a gameplay disconnect."));
    }

    private void TrackPlayers(SoakGroupSnapshot group)
    {
        foreach (var player in group.Participants)
        {
            if (!roster.TryGetValue(player.Index, out var row))
            {
                row = new SoakParticipant { RunId = run.Id, PlayerIndex = player.Index,
                    InstanceId = player.InstanceId, Role = player.Role };
                roster.Add(player.Index, row);
                db.SoakParticipants.Add(row);
            }
            row.ProcessId ??= player.ProcessId;
            row.ProcessStartedUtc ??= player.ProcessStartedUtc?.UtcDateTime;
            if (player.Telemetry is { Ready: true, Connected: true }) row.ReadyUtc ??= DateTime.UtcNow;
            if (player.Exited && player.ProcessId.HasValue)
            {
                row.ExitedUtc ??= DateTime.UtcNow;
                row.ExitCode ??= player.ExitCode;
            }
        }
    }

    private void DetachSavedObservations()
    {
        foreach (var entry in db.ChangeTracker.Entries()
            .Where(e => e.Entity is SoakSample or SoakEvent or SoakPlayerLog).ToArray())
            entry.State = EntityState.Detached;
    }

    private void Record(SoakPlayerSnapshot player, double? gpuPercent)
    {
        var now = DateTime.UtcNow;
        var sample = new SoakSample { RunId = run.Id, PlayerIndex = player.Index,
            Sequence = sequence, Utc = now, ElapsedSeconds = run.ElapsedSeconds, PrivateBytes = player.PrivateBytes,
            WorkingSetBytes = player.WorkingSetBytes, GpuPercent = gpuPercent };
        if (player.TotalCpuSeconds is double cpu)
        {
            if (previousCpu.TryGetValue(player.Index, out var before) && run.ElapsedSeconds > before.Time && cpu >= before.Cpu)
                sample.CpuPercent = Math.Clamp(100 * (cpu - before.Cpu) /
                    ((run.ElapsedSeconds - before.Time) * Environment.ProcessorCount), 0, 100);
            previousCpu[player.Index] = (cpu, run.ElapsedSeconds);
        }
        if (player.Telemetry is { } game && (!lastTelemetry.TryGetValue(player.Index, out var priorStamp) || game.Utc > priorStamp))
        {
            lastTelemetry[player.Index] = game.Utc;
            // Keep failures even if a player drops, but do not credit stale or disconnected gameplay.
            if (game.Ready && game.Connected)
            {
                sample.ActivityCycles = game.Cycles;
                sample.CheckpointHash = game.CheckpointHash;
                sample.AcceptedInputs = game.AcceptedInputs;
                sample.AuthoritativeShots = game.Shots;
            }
            sample.Errors = game.Errors;
            sample.Disconnects = game.Disconnects;
            sample.DroppedEvents = game.DroppedEvents;
            if (player.Index > 0 && game.RttMs.HasValue && game.RttUtc is { } source &&
                (!lastRtt.TryGetValue(player.Index, out var last) || source > last))
            {
                sample.GameRttUtc = source.UtcDateTime;
                sample.GameRttMs = game.RttMs;
                lastRtt[player.Index] = source;
            }
            var prior = counts.GetValueOrDefault(player.Index);
            if (game.Errors > prior.Errors)
                AddEvent("Unity error", $"{game.Errors - prior.Errors} new · {game.LastError}", player.Index);
            if (game.Disconnects > prior.Disconnects)
                AddEvent("Gameplay disconnect", game.LastDisconnect ?? $"{game.Disconnects - prior.Disconnects} unexpected departure(s).", player.Index);
            counts[player.Index] = (game.Errors, game.Disconnects);
        }
        db.SoakSamples.Add(sample);
    }

    private void AddEvent(string kind, string message, int? player = null) => db.SoakEvents.Add(
        new SoakEvent { RunId = run.Id, Sequence = ++eventSequence, Utc = DateTime.UtcNow,
            ElapsedSeconds = run.ElapsedSeconds, Kind = kind, Message = SoakPlayerLogCapture.Sanitize(message), PlayerIndex = player });

    public async Task SaveCleanupAsync(SoakGroupSnapshot? stopped)
    {
        if (stopped is not null)
        {
            TrackPlayers(stopped);
            logCapture.Read(db, run, stopped);
        }
        foreach (var player in roster.Values)
            player.CleanupOutcome = player.ExitedUtc.HasValue ? "Exited" :
                player.ProcessId == null ? "Never launched" : "Exit unverified";
        var released = stopped?.ResourcesReleased == true && roster.Values.All(p => p.ProcessId == null || p.ExitedUtc.HasValue);
        run.CleanupOutcome = released ? "Released" : "Pending";
        var finished = released && run.ReportJson.Length > 0 && run.Verdict.Length > 0;
        run.State = finished ? "Finished" : "CleaningUp";
        run.FinishedUtc = finished ? DateTime.UtcNow : null;
        AddEvent("Cleanup", released ? "Owned players exited and group resources were released." : "Resource release has not been confirmed.");
        await db.SaveChangesAsync();
    }
}
