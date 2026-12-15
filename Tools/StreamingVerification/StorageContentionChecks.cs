using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using PlaytestOps.Web.Streaming;
using System.Text.Json;

// Block only the fixture's file operations. Signaling, player identities, expiry,
// startup and teardown run through the production supervisor and real child sockets.
internal sealed class StorageContentionChecks : UnattendedPlayerFiles
{
    private Action? beforeOpen, beforeWrite;

    public static void Register(IServiceCollection services)
    {
        services.AddSingleton(provider => new StreamingSupervisor(
            provider.GetRequiredService<StreamingArtifactValidator>(),
            provider.GetRequiredService<IWebHostEnvironment>(),
            provider.GetRequiredService<ISteamStreamingLauncher>()) { PlayerFiles = new StorageContentionChecks() });
    }

    internal override Stream OpenSnapshot(string directory)
    {
        Interlocked.Exchange(ref beforeOpen, null)?.Invoke();
        return base.OpenSnapshot(directory);
    }

    internal override void ReleaseActivity(string directory, string id)
    {
        Interlocked.Exchange(ref beforeWrite, null)?.Invoke();
        base.ReleaseActivity(directory, id);
    }

    private async Task<T> DuringStall<T>(bool write, Func<T> operation, Func<Task> concurrent)
    {
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Stall()
        {
            blocked.TrySetResult();
            if (!resume.Task.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Storage probe failed to resume.");
        }
        if (write) beforeWrite = Stall;
        else beforeOpen = Stall;
        var pending = Task.Factory.StartNew(operation, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(6));
            await Task.Run(concurrent).WaitAsync(TimeSpan.FromSeconds(8));
            if (pending.IsCompleted) throw new InvalidOperationException("Expected the file operation to remain blocked.");
        }
        finally
        {
            resume.TrySetResult();
            beforeOpen = beforeWrite = null;
        }
        return await pending.WaitAsync(TimeSpan.FromSeconds(6));
    }

    public static async Task Verify(StreamingSupervisor supervisor, string build, string origin, string scratch,
        Action<bool, string> check)
    {
        var storage = (StorageContentionChecks)supervisor.PlayerFiles;
        var soak = Guid.NewGuid().ToString("N");
        var load = Guid.NewGuid().ToString("N");
        var ct = CancellationToken.None;
        async Task Stamp(string id)
        {
            var players = supervisor.Snapshots();
            foreach (var state in players)
            {
                var path = Path.Combine(scratch, "App_Data", "Streaming", id, state.InstanceId!, "soak-state.json");
                await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
                {
                    groupId = id, sessionId = state.SessionId, instanceId = state.InstanceId, utc = DateTimeOffset.UtcNow,
                    ready = true, connected = true, playerCount = players.Count, cycles = 1, acceptedInputs = 30, shots = 1,
                    errors = 0, disconnects = 0, hasRtt = false
                }));
            }
        }
        async Task FreshHeartbeats()
        {
            var after = DateTimeOffset.UtcNow;
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            while (supervisor.Snapshots() is not [var host, var client] ||
                !(host.LastHeartbeatUtc > after && client.LastHeartbeatUtc > after && host.GameReady && client.GameReady))
                await Task.Delay(25, guard.Token);
        }
        async Task VerifyPeerProgress(string id, string kind, Func<SoakGroupSnapshot?> read, Func<bool> begin)
        {
            await FreshHeartbeats();
            await Stamp(id);
            var snapshot = await storage.DuringStall(false, read, FreshHeartbeats);
            check(snapshot?.Participants.Count == 2 && snapshot.Participants.All(p => p.Telemetry?.Ready == true),
                $"{kind} accepts both runtime heartbeats while a snapshot read is blocked.");
            await Stamp(id);
            check(await storage.DuringStall(true, begin, FreshHeartbeats),
                $"{kind} accepts both runtime heartbeats while publishing a start marker.");
        }
        try
        {
            check((await supervisor.StartSoakAsync(soak, build, 2, 38, origin, ct)).Error == null,
                "Storage probe admits a private soak group.");
            await VerifyPeerProgress(soak, "Soak", () => supervisor.ReadSoak(soak), () => supervisor.BeginSoakActivity(soak));
            var obsolete = await storage.DuringStall(false, () => supervisor.ReadSoak(soak), async () =>
            {
                check((await supervisor.StopSoakAsync(soak, ct))?.ResourcesReleased == true,
                    "Cleanup can release owned resources while a snapshot read is stalled.");
                check((await supervisor.StartLoadAsync(load, build, 2, 4, 39, origin, ct)).Error == null,
                    "A new load group can start without waiting for the obsolete read.");
            });
            check(obsolete == null && supervisor.ReadSoak(soak) == null && supervisor.ReadLoad(soak) == null,
                "The old reading cannot be published after a replacement group takes ownership.");
            await VerifyPeerProgress(load, "Load", () => supervisor.ReadLoad(load), () => supervisor.BeginLoadActivity(load));
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                try
                {
                    await supervisor.AddLoadPlayersAsync(load, 3, cancelled.Token);
                    throw new InvalidOperationException("A cancelled load batch was admitted.");
                }
                catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
                check(supervisor.Snapshots().Count == 2, "Cancellation before load admission leaves the initial roster intact.");
            }
            await Stamp(load);
            var oldRoster = await storage.DuringStall(false, () => supervisor.BeginLoadActivity(load), async () =>
            {
                check((await supervisor.AddLoadPlayersAsync(load, 3, ct)).Error == null,
                    "Adding a load player can proceed while an old roster read is blocked.");
            });
            var newcomer = supervisor.Snapshots().Single(s => s.Index == 2);
            var marker = Path.Combine(scratch, "App_Data", "Streaming", load, newcomer.InstanceId!, "soak-start");
            check(!oldRoster && !File.Exists(marker),
                "A stale two-player barrier cannot release a newly admitted third participant.");
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                while (supervisor.Snapshots().Any(s => !s.GameReady)) await Task.Delay(25, deadline.Token);
            }
            await Stamp(load);
            var interrupted = await storage.DuringStall(false, () => supervisor.BeginLoadActivity(load), async () =>
            {
                var receipt = await supervisor.StopLoadAsync(load, ct);
                check(receipt is { ResourcesReleased: true, Participants.Count: 3 } &&
                    receipt.Participants.All(p => p.Exited) && !supervisor.IsBuildInUse(build),
                    "Stop releases the full load roster during a blocked startup read.");
            });
            check(!interrupted && !File.Exists(marker),
                "Resuming an interrupted startup cannot publish a marker to a stopped load player.");
        }
        finally
        {
            await supervisor.StopSoakAsync(soak, ct);
            await supervisor.StopLoadAsync(load, ct);
        }
    }
}
