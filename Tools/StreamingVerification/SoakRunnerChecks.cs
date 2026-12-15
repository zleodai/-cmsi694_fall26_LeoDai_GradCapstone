using System.Diagnostics;
using System.Text.Json;
using PlaytestOps.Web.Streaming;

internal static class SoakRunnerChecks
{
    private static ProcessStartInfo Self(params string[] args)
    {
        var path = Path.ChangeExtension(typeof(SoakRunnerChecks).Assembly.Location, ".exe");
        var info = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(path)! };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    public static async Task RunJobOwner(string receipt)
    {
        using var job = new SoakProcessJob();
        using var player = job.Start(Self("--soak-wait-with-child", receipt + ".helper"));
        await File.WriteAllTextAsync(receipt + ".pending", player.Id.ToString());
        File.Move(receipt + ".pending", receipt);
        await player.WaitForExitAsync();
    }

    public static async Task RunHelperParent(string receipt)
    {
        using var helper = Process.Start(Self("--soak-wait"))!;
        await File.WriteAllTextAsync(receipt + ".pending", helper.Id.ToString());
        File.Move(receipt + ".pending", receipt);
        await helper.WaitForExitAsync();
    }

    public static async Task VerifyCrashCleanup(string scratch, Action<bool, string> check)
    {
        var first = new FaultingPin(Path.Combine(scratch, "faulting.pin"));
        var secondPath = Path.Combine(scratch, "second.pin");
        var second = File.Open(secondPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        var artifact = new StreamingArtifact("fixture", "fixture", [first, second]);
        try { artifact.Dispose(); throw new InvalidOperationException("Cleanup failure was hidden."); }
        catch (AggregateException error)
        {
            using var reopened = File.Open(secondPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            check(error.GetBaseException() is IOException, "failed build-pin close still releases subsequent pins and reports cleanup uncertainty");
        }
        var receipt = Path.Combine(scratch, "crash-probe.txt");
        using var owner = Process.Start(Self("--soak-job-owner", receipt))!;
        using var unrelated = Process.Start(Self("--soak-wait"))!;
        try
        {
            await Until(() => File.Exists(receipt) && File.Exists(receipt + ".helper"), "Windows job created native child and descendant");
            using var child = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(receipt)));
            using var helper = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(receipt + ".helper")));
            check(!child.HasExited, "owned native player exists before coordinator crash");
            using var sampled = new StreamingOwnedProcess(child);
            var before = sampled.ReadResources();
            child.Refresh();
            // The idle fixture can still allocate a few pages during runtime startup.
            const long tolerance = 2 * 1024 * 1024;
            check(before.PrivateBytes > 0 && before.WorkingSetBytes > 0 &&
                Math.Abs(before.PrivateBytes - child.PrivateMemorySize64) <= tolerance &&
                Math.Abs(before.WorkingSetBytes - child.WorkingSet64) <= tolerance,
                "retained handle reports the same private and resident byte counts as the idle native fixture");
            var after = sampled.ReadResources();
            check(before.TotalCpuSeconds >= 0 && after.TotalCpuSeconds >= before.TotalCpuSeconds &&
                after.TotalCpuSeconds <= child.TotalProcessorTime.TotalSeconds, "CPU measurements are cumulative for the owned process");
            owner.Kill();
            await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            check(child.HasExited && helper.HasExited && !unrelated.HasExited,
                "OS reaps owned player and descendants after coordinator crash while leaving the unrelated same-name process alive");
            sampled.Dispose();
            try { sampled.ReadResources(); throw new InvalidOperationException("Sampled a released handle."); }
            catch (ObjectDisposedException) { check(true, "resource collection cannot reopen a disposed process"); }
        }
        finally
        {
            if (!owner.HasExited) owner.Kill();
            if (!unrelated.HasExited) unrelated.Kill();
            await Task.WhenAll(owner.WaitForExitAsync(), unrelated.WaitForExitAsync());
        }
    }

    private sealed class FaultingPin(string path) : FileStream(path, FileMode.Create)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) throw new IOException("Injected pin cleanup failure.");
        }
    }

    public static async Task VerifyGroup(StreamingSupervisor supervisor, string build, string origin, string scratch, Action<bool, string> check)
    {
        var id = Guid.NewGuid().ToString("N");
        var result = await supervisor.StartSoakAsync(id, build, 2, 17, origin, CancellationToken.None);
        check(result.Error == null && result.State?.GroupId == id, "soak admitted with durable run identity");
        try
        {
            await Until(() => supervisor.Snapshots().All(s => s.GameReady), "soak fixture readiness");
            var states = supervisor.Snapshots();
            check(!supervisor.BeginSoakActivity(id), "lobby signaling alone cannot open activity barrier");
            check(supervisor.IssueViewerGrant(states[0].SessionId!) is null, "video and browser controls are disabled for a soak");
            check((await supervisor.StopGroupAsync(CancellationToken.None)).StatusCode == 409, "interactive stop cannot interrupt the soak");
            check((await supervisor.StartSessionAsync(new(build), origin, CancellationToken.None)).StatusCode == 409, "soak shares interactive admission");
            foreach (var state in states)
            {
                var file = Path.Combine(scratch, "App_Data", "Streaming", id, state.InstanceId!, "soak-state.json");
                async Task Sample(string instanceId, DateTimeOffset utc) =>
                    await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new { groupId = id, sessionId = state.SessionId, instanceId,
                        utc, ready = true, connected = true, cycles = 7, acceptedInputs = 12, shots = 4, errors = 1,
                        disconnects = 0, lastError = "tagged", hasRtt = true, rttMs = 12.5, rttUtc = utc, checkpointHash = 17 }));
                await Sample(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
                check(supervisor.ReadSoak(id)!.Participants[state.Index].Telemetry == null, "sample attributed to wrong player rejected");
                await Sample(state.InstanceId!, DateTimeOffset.UtcNow.AddSeconds(-10));
                check(supervisor.ReadSoak(id)!.Participants[state.Index].Telemetry == null, "stale game data excluded from coverage");
                await Sample(state.InstanceId!, DateTimeOffset.UtcNow);
            }
            check(supervisor.BeginSoakActivity(id) && supervisor.BeginSoakActivity(id), "all-player activity barrier is idempotent");
            var sample = supervisor.ReadSoak(id)!;
            check(sample.Participants.All(p => p.ProcessId > 0 && p.ProcessStartedUtc.HasValue && p.TotalCpuSeconds >= 0 && p.PrivateBytes > 0 &&
                p.Telemetry is { AcceptedInputs: 12, Shots: 4, Cycles: 7, Errors: 1 }), "owned process identity, resources and game activity sampled together");
            check(sample.Participants[0].Telemetry!.RttMs == null && sample.Participants[1].Telemetry!.RttMs == 12.5, "soak uses client game RTT and excludes host loopback");
            File.WriteAllText(Path.Combine(scratch, "App_Data", "Streaming", id, states[1].InstanceId!, "exit-now"), "exit");
            await Until(() => supervisor.ReadSoak(id)!.Participants.All(p => p.Exited), "fixture peer exit stops each process");
            check(supervisor.IsBuildInUse(build) && (await supervisor.StartSessionAsync(new(build), origin, CancellationToken.None)).StatusCode == 409,
                "unexpected exit preserves the file pin and final snapshot until coordinator collects cleanup");
        }
        finally
        {
            var receipt = await supervisor.StopSoakAsync(id, CancellationToken.None);
            check(receipt is { ResourcesReleased: true, Failure: not null } && receipt.Participants.All(p => p.Exited),
                "cleanup receipt includes every process even when one player failed");
        }
        var retryId = Guid.NewGuid().ToString("N");
        check((await supervisor.StartSoakAsync(retryId, build, 2, 17, origin, CancellationToken.None)).Error == null,
            "same approved build can immediately start a new soak after cleanup");
        await Until(() => supervisor.Snapshots().All(s => s.GameReady), "unresponsive fixture readiness");
        var host = supervisor.Snapshots()[0];
        File.WriteAllText(Path.Combine(scratch, "App_Data", "Streaming", retryId, host.InstanceId!, "fixture-ignore-stop"), "ignore");
        var escalated = await supervisor.StopSoakAsync(retryId, CancellationToken.None);
        check(escalated is { ResourcesReleased: true } && escalated.Participants.All(p => p.Exited) &&
            escalated.Participants[0].ExitCode is not (null or 0), "unresponsive player is terminated and verified before release");
    }

    private static async Task Until(Func<bool> condition, string description)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!condition())
        {
            if (deadline.IsCancellationRequested) throw new TimeoutException(description);
            await Task.Delay(50);
        }
    }
}
