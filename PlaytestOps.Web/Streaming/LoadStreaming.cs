namespace PlaytestOps.Web.Streaming;

public sealed partial class StreamingSupervisor
{
    public const string LoadProfile = "arena-load-v1";

    public Task<StreamingResult> StartLoadAsync(string runId, string buildId, int initialPlayerCount, int peakPlayerCount,
        int seed, string origin, CancellationToken ct, bool graphicsEnabled = false)
    {
        if (!Guid.TryParseExact(runId, "N", out _))
            throw new ArgumentException("A load run requires a unique run identifier.", nameof(runId));
        var request = new StreamingStartRequest(buildId, 640, 360, InstanceCount: initialPlayerCount, LaunchProfile: "arena-kcp");
        return StartGroupAsync(request, origin, runId, seed, ct, graphicsEnabled, peakPlayerCount);
    }

    public async Task<StreamingResult> AddLoadPlayersAsync(string runId, int targetPlayerCount, CancellationToken ct)
    {
        await lifecycle.WaitAsync(ct);
        try
        {
            lock (gate)
            {
                if (group is not { LoadPeakPlayerCount: { } peak } active || active.Id != runId)
                    return new(null, "The owned load run is unavailable.", 404);
                if (shuttingDown || active.Stopping || active.Failure is not null)
                    return new(null, active.Failure ?? "The load run is stopping.", 409);
                var host = active.Sessions[0];
                var currentCount = active.Sessions.Count;
                if (targetPlayerCount < currentCount || targetPlayerCount > peak)
                    return new(null, "The next player count must be within the load run's approved ramp.", 400);
                if (targetPlayerCount == currentCount) return new(View(host), null);
                if (!active.Startup.IsCompletedSuccessfully || active.Sessions.Any(player => player.Exited || !player.LoadActivityReleased))
                    return new(null, "Wait for the current players to reach gameplay before adding another batch.", 409);

                var request = new StreamingStartRequest(host.BuildId, host.Width, host.Height, InstanceCount: targetPlayerCount,
                    LaunchProfile: "arena-kcp");
                var newcomers = new List<Session>();
                try
                {
                    for (var index = currentCount; index < targetPlayerCount; index++)
                        newcomers.Add(ReservePlayer(active, request, host.Origin, index));
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
                {
                    foreach (var player in newcomers) player.Audit?.Dispose();
                    active.Failure = "Could not reserve private storage for the next load batch.";
                    return new(View(host), active.Failure, 409);
                }

                active.Sessions.AddRange(newcomers);
                foreach (var player in newcomers)
                {
                    LaunchChild(player);
                    if (player.State != "Failed") continue;
                    active.Failure = $"Could not launch load player {player.Index + 1}: {player.Message}";
                    return new(View(host), active.Failure, 409);
                }
                return new(View(host), null);
            }
        }
        finally { lifecycle.Release(); }
    }

    public SoakGroupSnapshot? ReadLoad(string runId)
    {
        lock (gate) return group is { LoadPeakPlayerCount: not null } active && active.Id == runId ? SoakView(active) : null;
    }

    // One readiness barrier per batch. The host's game adapter counts server-owned avatars.
    // Existing participants keep their marker and continue working throughout the ramp.
    public bool BeginLoadActivity(string runId)
    {
        lock (gate)
        {
            if (group is not { LoadPeakPlayerCount: not null, Stopping: false, Failure: null } active || active.Id != runId)
                return false;
            if (!active.Startup.IsCompletedSuccessfully || active.Sessions.Any(player => player.Exited || !player.Ready || !player.GameReady)) return false;
            var host = ReadSoakGame(active.Sessions[0]);
            if (host is not { Ready: true, Connected: true } || host.PlayerCount != active.Sessions.Count) return false;
            if (active.Sessions.Skip(1).Any(player => ReadSoakGame(player) is not { Ready: true, Connected: true })) return false;
            foreach (var player in active.Sessions.Where(player => !player.LoadActivityReleased))
            {
                File.WriteAllText(Path.Combine(player.StoragePath, "soak-start"), active.Id);
                player.LoadActivityReleased = true;
            }
            return true;
        }
    }

    public Task<SoakGroupSnapshot?> StopLoadAsync(string runId, CancellationToken ct) => StopUnattendedAsync(runId, true, ct);

    private static string UnattendedCancelMessage(Group group) => group.LoadPeakPlayerCount.HasValue
        ? "Cancel this run from the Load Testing dashboard."
        : "Cancel this run from the Soak dashboard.";
}
