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
        var newcomers = new List<Session>();
        Group? admitted = null;
        try
        {
            Group active;
            Session host;
            int currentCount;
            lock (gate)
            {
                if (group is not { LoadPeakPlayerCount: { } peak } owner || owner.Id != runId)
                    return new(null, "The owned load run is unavailable.", 404);
                active = owner;
                if (shuttingDown || active.Stopping || active.Failure is not null)
                    return new(null, active.Failure ?? "The load run is stopping.", 409);
                host = active.Sessions[0];
                currentCount = active.Sessions.Count;
                if (targetPlayerCount < currentCount || targetPlayerCount > peak)
                    return new(null, "The next player count must be within the load run's approved ramp.", 400);
                if (targetPlayerCount == currentCount) return new(View(host), null);
                if (!active.Startup.IsCompletedSuccessfully || active.Sessions.Any(player => !ReadyToStart(player) || !player.LoadActivityReleased))
                    return new(null, "Wait for the current players to reach gameplay before adding another batch.", 409);
            }

            // Creating private directories and audit files can stall on a busy drive. The
            // sessions stay private until we revalidate ownership and publish the whole batch.
            var request = new StreamingStartRequest(host.BuildId, host.Width, host.Height, InstanceCount: targetPlayerCount,
                LaunchProfile: "arena-kcp");
            try
            {
                for (var index = currentCount; index < targetPlayerCount; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    newcomers.Add(ReservePlayer(active, request, host.Origin, index));
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
            {
                lock (gate)
                {
                    active.Failure ??= "Could not reserve private storage for the next load batch.";
                    return new(View(host), active.Failure, 409);
                }
            }

            ct.ThrowIfCancellationRequested();
            lock (gate)
            {
                if (shuttingDown || !ReferenceEquals(active, group) || active.Stopping || active.Failure != null ||
                    active.Sessions.Count != currentCount || !active.Sessions.All(ReadyToStart))
                    return new(View(host), active.Failure ?? "The load run stopped during batch preparation.", 409);
                active.Sessions.AddRange(newcomers);
                admitted = active;
            }

            // Keep each launch atomic with respect to the exit watcher, but let the existing
            // players process heartbeats between launches.
            foreach (var player in newcomers)
            {
                ct.ThrowIfCancellationRequested();
                lock (gate)
                {
                    if (shuttingDown || active.Stopping || active.Failure != null ||
                        active.Sessions.Any(peer => peer.Exited || peer.Stopping || peer.State == "Failed"))
                        return new(View(host), active.Failure ?? "The load run is stopping.", 409);
                    LaunchChild(player);
                    if (player.State != "Failed") continue;
                    active.Failure = $"Could not launch load player {player.Index + 1}: {player.Message}";
                    return new(View(host), active.Failure, 409);
                }
            }
            ct.ThrowIfCancellationRequested();
            lock (gate) return new(View(host), null);
        }
        catch (OperationCanceledException) when (admitted != null && ct.IsCancellationRequested)
        {
            // The roster is already visible. Stop both launched and reserved
            // members before propagating cancellation to the coordinator,
            // which retains the build pin until it has recorded cleanup.
            await StopChildrenAsync(admitted, null);
            throw;
        }
        finally
        {
            try
            {
                if (admitted == null)
                    foreach (var player in newcomers) player.Audit?.Dispose();
            }
            finally { lifecycle.Release(); }
            if (admitted == null)
                await Task.WhenAll(newcomers.Select(player => player.Audit?.Completion ?? Task.CompletedTask));
        }
    }

    public SoakGroupSnapshot? ReadLoad(string runId) => ReadUnattended(runId, load: true);

    // Existing participants keep their activity marker throughout the ramp.
    public bool BeginLoadActivity(string runId) => BeginActivity(runId, load: true);

    public Task<SoakGroupSnapshot?> StopLoadAsync(string runId, CancellationToken ct) => StopUnattendedAsync(runId, true, ct);

    private static string UnattendedCancelMessage(Group group) => group.LoadPeakPlayerCount.HasValue
        ? "Cancel this run from the Load Testing dashboard."
        : "Cancel this run from the Soak dashboard.";
}
