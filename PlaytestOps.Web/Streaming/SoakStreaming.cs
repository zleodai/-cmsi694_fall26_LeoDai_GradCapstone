using System.ComponentModel;
using System.Text.Json;

namespace PlaytestOps.Web.Streaming;

public sealed record SoakGroupSnapshot(string RunId, bool ResourcesReleased, string? Failure,
    IReadOnlyList<SoakPlayerSnapshot> Participants);

public sealed record SoakPlayerSnapshot(string InstanceId, int Index, string Role, int? ProcessId,
    DateTimeOffset? ProcessStartedUtc, bool Exited, int? ExitCode, long? PrivateBytes,
    double? TotalCpuSeconds, SoakGameSnapshot? Telemetry, long? WorkingSetBytes = null, IReadOnlyList<StreamingLog>? Logs = null);

public sealed record SoakGameSnapshot(DateTimeOffset Utc, bool Ready, bool Connected, int Cycles,
    long AcceptedInputs, long Shots, int Errors, int Disconnects, string? LastError, double? RttMs,
    int DroppedEvents, string? LastDisconnect, DateTimeOffset? RttUtc, uint? CheckpointHash, int? PlayerCount = null,
    int? AttemptedInputs = null, int? ServerTickRate = null, double? ServerNetworkUpdateMs = null);

internal class UnattendedPlayerFiles
{
    internal virtual Stream OpenSnapshot(string directory) => new FileStream(
        Path.Combine(directory, "soak-state.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    internal virtual void ReleaseActivity(string directory, string id) =>
        File.WriteAllText(Path.Combine(directory, "soak-start"), id);
}

public sealed partial class StreamingSupervisor
{
    public const string SoakProfile = "arena-soak-v1";
    internal UnattendedPlayerFiles PlayerFiles { get; init; } = new();

    public Task<StreamingResult> StartSoakAsync(string runId, string buildId, int playerCount, int seed, string origin, CancellationToken ct, bool graphicsEnabled = false)
    {
        if (!Guid.TryParseExact(runId, "N", out _))
            throw new ArgumentException("A soak run requires a unique run identifier.", nameof(runId));
        return StartGroupAsync(new(buildId, 640, 360, InstanceCount: playerCount, LaunchProfile: "arena-kcp"), origin, runId, seed, ct, graphicsEnabled);
    }

    public SoakGroupSnapshot? ReadSoak(string runId) => ReadUnattended(runId, load: false);

    public bool BeginSoakActivity(string runId) => BeginActivity(runId, load: false);

    // Capture only stable identity under the signaling lock. A stalled disk or process
    // sample must never prevent the runtime handler from accepting heartbeats.
    private sealed class PlayerSample(Session session)
    {
        public readonly string RunId = session.Group.Id;
        public readonly string SessionId = session.Id;
        public readonly string InstanceId = session.InstanceId;
        public readonly int Index = session.Index;
        public readonly string StoragePath = session.StoragePath;
        public readonly bool Load = session.Group.LoadPeakPlayerCount.HasValue;
        public readonly bool Exited = session.Exited;
        public readonly IStreamingOwnedProcess? Child = session.Child;
        public SoakGameSnapshot? Telemetry;
        public (long PrivateBytes, long WorkingSetBytes, double TotalCpuSeconds)? Resources;

        public bool Matches(Session current) => ReferenceEquals(session, current) && current.Id == SessionId &&
            current.InstanceId == InstanceId && current.Index == Index && ReferenceEquals(current.Child, Child) &&
            current.Exited == Exited;
    }

    private static bool Fresh(DateTimeOffset utc, DateTimeOffset now) => (now - utc).TotalSeconds is >= -1 and <= 5;

    private SoakGroupSnapshot? ReadUnattended(string runId, bool load)
    {
        Group active;
        PlayerSample[] samples;
        lock (gate)
        {
            if (group is not { SoakSeed: not null } owner || owner.Id != runId || owner.LoadPeakPlayerCount.HasValue != load)
                return null;
            active = owner;
            samples = active.Sessions.Select(player => new PlayerSample(player)).ToArray();
        }
        foreach (var sample in samples)
        {
            if (!sample.Exited && sample.Child is StreamingOwnedProcess child)
            {
                try { sample.Resources = child.ReadResources(); }
                // Exit/disposal may win the race. Never look up a replacement process by PID.
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
            }
            sample.Telemetry = ReadSoakGame(sample);
        }
        lock (gate) return ReferenceEquals(group, active) ? SoakView(active, samples) : null;
    }

    // Readiness can be revoked while storage is being sampled, before the
    // exit observer has had time to stop the rest of the group.
    private static bool ReadyToStart(Session player) =>
        player.Ready && player.GameReady && !player.Exited && !player.Stopping && player.State != "Failed";

    private bool BeginActivity(string runId, bool load)
    {
        Group active;
        PlayerSample[] samples;
        lock (gate)
        {
            if (group is not { SoakSeed: not null, Stopping: false, Failure: null } owner ||
                owner.Id != runId || owner.LoadPeakPlayerCount.HasValue != load || shuttingDown) return false;
            if ((load && !owner.Startup.IsCompletedSuccessfully) || !owner.Sessions.All(ReadyToStart)) return false;
            if (!load && owner.ActivityStarted) return true;
            active = owner;
            samples = active.Sessions.Select(player => new PlayerSample(player)).ToArray();
        }
        foreach (var sample in samples)
        {
            sample.Telemetry = ReadSoakGame(sample);
            if (sample.Telemetry is not { Ready: true, Connected: true } ||
                load && sample.Index == 0 && sample.Telemetry.PlayerCount != samples.Length) return false;
        }

        // Serialize publishing against explicit stop/replacement and batch admission. Reads
        // above hold neither lock, so a slow read cannot prevent cancellation or shutdown.
        if (!lifecycle.Wait(0)) return false;
        try
        {
            bool Current()
            {
                if (!ReferenceEquals(group, active) || active.Stopping || shuttingDown || active.Failure != null ||
                    active.Sessions.Count != samples.Length) return false;
                var now = DateTimeOffset.UtcNow;
                return samples.All(p => p.Matches(active.Sessions[p.Index]) && ReadyToStart(active.Sessions[p.Index]) &&
                    Fresh(p.Telemetry!.Utc, now));
            }
            lock (gate)
            {
                if (!Current()) return false;
                if (!load && active.ActivityStarted) return true;
            }
            foreach (var sample in samples)
            {
                lock (gate)
                {
                    var player = active.Sessions[sample.Index];
                    if (active.Stopping || shuttingDown || active.Failure != null || !sample.Matches(player) ||
                        !ReadyToStart(player) || !Fresh(sample.Telemetry!.Utc, DateTimeOffset.UtcNow)) return false;
                    if (load && player.LoadActivityReleased) continue;
                }
                PlayerFiles.ReleaseActivity(sample.StoragePath, runId);
            }
            lock (gate)
            {
                if (!Current()) return false;
                if (load) foreach (var player in active.Sessions) player.LoadActivityReleased = true;
                else active.ActivityStarted = true;
                return true;
            }
        }
        finally { lifecycle.Release(); }
    }

    public Task<SoakGroupSnapshot?> StopSoakAsync(string runId, CancellationToken ct) => StopUnattendedAsync(runId, false, ct);

    private async Task<SoakGroupSnapshot?> StopUnattendedAsync(string runId, bool load, CancellationToken ct)
    {
        await lifecycle.WaitAsync(ct);
        try
        {
            Group? active;
            lock (gate) active = group is { SoakSeed: not null } g && g.Id == runId && g.LoadPeakPlayerCount.HasValue == load ? g : null;
            if (active is null) return null;
            try { await StopChildrenAsync(active, null); }
            catch (Exception ex)
            {
                lock (gate) active.Failure ??= "Stopping the test failed: " + ex.GetBaseException().Message;
            }
            try
            {
                bool stillRunning;
                lock (gate) stillRunning = active.Sessions.Any(s => s.Started && !s.Exited);
                // Graceful stop and exact-PID fallback were already attempted. Terminating
                // the owned job covers remaining roots or helpers before waiting for exit.
                if (stillRunning && !active.ReleaseAfterReport!.Task.IsCompleted)
                    await active.Job!.FinishAsync();
            }
            catch (Win32Exception ex)
            {
                lock (gate) active.Failure ??= "Windows could not confirm process termination: " + ex.Message;
                // Closing our final job handle independently enforces kill-on-close.
                active.Job!.Dispose();
            }
            finally { active.ReleaseAfterReport!.TrySetResult(); }
            try { await active.Completion.WaitAsync(ct); }
            catch (Exception ex) when (active.Completion.IsFaulted)
            {
                lock (gate) active.Failure ??= "Test cleanup could not be confirmed: " + ex.GetBaseException().Message;
            }
            lock (gate)
            {
                // A cleanup receipt needs the final ownership, logs and exits. Reopening the
                // stopped players' telemetry files would delay releasing the lifecycle lock.
                var receipt = SoakView(active, []);
                active.SoakReleased = receipt.ResourcesReleased;
                return receipt;
            }
        }
        finally { lifecycle.Release(); }
    }

    // Called under gate. A child can launch, exit or join while the samples are being read.
    // Return its current lifecycle and logs without attributing another process's readings.
    private static SoakGroupSnapshot SoakView(Group g, PlayerSample[] samples)
    {
        var now = DateTimeOffset.UtcNow;
        var players = new List<SoakPlayerSnapshot>(g.Sessions.Count);
        foreach (var session in g.Sessions)
        {
            var sample = samples.ElementAtOrDefault(session.Index);
            if (sample != null && !sample.Matches(session)) sample = null;
            var resources = sample?.Resources;
            var telemetry = sample?.Telemetry;
            if (telemetry != null && !Fresh(telemetry.Utc, now)) telemetry = null;
            else if (telemetry?.RttUtc is { } pong && !Fresh(pong, now))
                telemetry = telemetry with { RttMs = null, RttUtc = null };
            players.Add(new(session.InstanceId, session.Index, session.Role, session.ProcessId, session.ProcessStartedUtc,
                session.Exited, session.ExitCode, resources?.PrivateBytes, resources?.TotalCpuSeconds, telemetry,
                resources?.WorkingSetBytes, session.Logs.ToArray()));
        }
        return new(g.Id, g.Completion.IsCompletedSuccessfully, g.Failure, players);
    }

    private SoakGameSnapshot? ReadSoakGame(PlayerSample session)
    {
        try
        {
            var path = Path.Combine(session.StoragePath, "soak-state.json");
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
            using var stream = PlayerFiles.OpenSnapshot(session.StoragePath);
            if (stream.Length is <= 0 or > 65536) return null;
            using var json = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 4 });
            var m = json.RootElement;
            if (m.GetProperty("groupId").GetString() != session.RunId || m.GetProperty("sessionId").GetString() != session.SessionId ||
                m.GetProperty("instanceId").GetString() != session.InstanceId || !m.GetProperty("utc").TryGetDateTimeOffset(out var utc)) return null;
            if (!Fresh(utc, DateTimeOffset.UtcNow)) return null;
            var accepted = m.GetProperty("acceptedInputs").GetInt64();
            var shots = m.GetProperty("shots").GetInt64();
            if (accepted < 0 || shots < 0) return null;
            var connected = m.GetProperty("connected").GetBoolean();
            double? rtt = null;
            DateTimeOffset? rttUtc = null;
            if (session.Index > 0 && connected && m.GetProperty("hasRtt").GetBoolean() &&
                m.TryGetProperty("rttUtc", out var observed) && observed.ValueKind == JsonValueKind.String &&
                observed.TryGetDateTimeOffset(out var pong) && pong >= DateTimeOffset.UtcNow.AddSeconds(-5) && pong <= utc.AddSeconds(1) &&
                m.GetProperty("rttMs").TryGetDouble(out var milliseconds) && double.IsFinite(milliseconds) && milliseconds is >= 0 and <= 20000)
            {
                rtt = milliseconds;
                rttUtc = pong;
            }
            uint? checkpoint = m.TryGetProperty("checkpointHash", out var hash) && hash.TryGetUInt32(out var value) ? value : null;
            int? playerCount = m.TryGetProperty("playerCount", out var roster) && roster.ValueKind == JsonValueKind.Number &&
                roster.TryGetInt32(out var observedCount) && observedCount >= 0 ? observedCount : null;
            var load = session.Load;
            double? updateDuration = load && session.Index == 0 && m.TryGetProperty("serverNetworkUpdateMs", out var update) &&
                update.ValueKind == JsonValueKind.Number && update.TryGetDouble(out var duration) && double.IsFinite(duration) && duration >= 0
                ? duration : null;
            return new(utc, m.GetProperty("ready").GetBoolean(), connected, Number(m, "cycles", 0, int.MaxValue), accepted, shots,
                Number(m, "errors", 0, int.MaxValue), Number(m, "disconnects", 0, int.MaxValue), Text(m, "lastError", 2000, true),
                rtt, OptionalNumber(m, "droppedEvents", 0, int.MaxValue) ?? 0, Text(m, "lastDisconnect", 2000, true), rttUtc, checkpoint,
                playerCount, load ? OptionalNumber(m, "attemptedInputs", 0, int.MaxValue) : null,
                load && session.Index == 0 ? OptionalNumber(m, "serverTickRate", 0, int.MaxValue) : null, updateDuration);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or KeyNotFoundException or FormatException or OverflowException) { return null; }
    }
}
