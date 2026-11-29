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

public sealed partial class StreamingSupervisor
{
    public const string SoakProfile = "arena-soak-v1";

    public Task<StreamingResult> StartSoakAsync(string runId, string buildId, int playerCount, int seed, string origin, CancellationToken ct, bool graphicsEnabled = false)
    {
        if (!Guid.TryParseExact(runId, "N", out _))
            throw new ArgumentException("A soak run requires a unique run identifier.", nameof(runId));
        return StartGroupAsync(new(buildId, 640, 360, InstanceCount: playerCount, LaunchProfile: "arena-kcp"), origin, runId, seed, ct, graphicsEnabled);
    }

    public SoakGroupSnapshot? ReadSoak(string runId)
    {
        lock (gate) return group is { SoakSeed: not null, LoadPeakPlayerCount: null } active && active.Id == runId ? SoakView(active) : null;
    }

    public bool BeginSoakActivity(string runId)
    {
        lock (gate)
        {
            if (group is not { SoakSeed: not null, LoadPeakPlayerCount: null, Stopping: false } active || active.Id != runId) return false;
            if (active.ActivityStarted) return true;
            if (active.Sessions.Any(session => !session.Ready || !session.GameReady || session.Exited ||
                ReadSoakGame(session) is not { Ready: true, Connected: true })) return false;
            foreach (var player in active.Sessions)
                File.WriteAllText(Path.Combine(player.StoragePath, "soak-start"), active.Id);
            active.ActivityStarted = true;
            return true;
        }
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
                var receipt = SoakView(active);
                active.SoakReleased = receipt.ResourcesReleased;
                return receipt;
            }
        }
        finally { lifecycle.Release(); }
    }

    // Called under gate. Identity comes from the retained launch handle. Missing and stale
    // game observations are represented separately from real zeroes.
    private static SoakGroupSnapshot SoakView(Group g)
    {
        var players = new List<SoakPlayerSnapshot>(g.Sessions.Count);
        foreach (var session in g.Sessions)
        {
            (long PrivateBytes, long WorkingSetBytes, double TotalCpuSeconds)? resources = null;
            if (!session.Exited && session.Child is StreamingOwnedProcess child)
            {
                try { resources = child.ReadResources(); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
            }
            players.Add(new(session.InstanceId, session.Index, session.Role, session.ProcessId, session.ProcessStartedUtc,
                session.Exited, session.ExitCode, resources?.PrivateBytes, resources?.TotalCpuSeconds, ReadSoakGame(session),
                resources?.WorkingSetBytes, session.Logs.ToArray()));
        }
        return new(g.Id, g.Completion.IsCompletedSuccessfully, g.Failure, players);
    }

    private static SoakGameSnapshot? ReadSoakGame(Session session)
    {
        try
        {
            var path = Path.Combine(session.StoragePath, "soak-state.json");
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is <= 0 or > 65536) return null;
            using var json = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 4 });
            var m = json.RootElement;
            if (m.GetProperty("groupId").GetString() != session.Group.Id || m.GetProperty("sessionId").GetString() != session.Id ||
                m.GetProperty("instanceId").GetString() != session.InstanceId || !m.GetProperty("utc").TryGetDateTimeOffset(out var utc)) return null;
            var age = DateTimeOffset.UtcNow - utc;
            if (age > TimeSpan.FromSeconds(5) || age < TimeSpan.FromSeconds(-1)) return null;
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
            var load = session.Group.LoadPeakPlayerCount.HasValue;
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
