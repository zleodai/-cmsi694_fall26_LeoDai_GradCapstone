using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Soaks;
using PlaytestOps.Web.Streaming;

namespace PlaytestOps.Web.Loads;

public sealed class LoadCoordinator(IServiceScopeFactory scopes, StreamingSupervisor supervisor,
    ILogger<LoadCoordinator> logger) : IHostedService
{
    private readonly SemaphoreSlim admission = new(1, 1);
    private readonly CancellationTokenSource shutdown = new();
    private CancellationTokenSource? runCancellation;
    private Task worker = Task.CompletedTask;
    private string? activeId;

    public async Task StartAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        using var ownership = OpenOwnership(db);
        if (ownership is not null) await ReconcileAsync(db, ct);
    }

    public async Task<LoadStartResult> RequestAsync(LoadRequest request, string origin, CancellationToken ct)
    {
        if (!Guid.TryParseExact(request.RequestKey, "N", out _) || !Guid.TryParseExact(request.BuildId, "N", out _))
            return new(null, "Select an approved build and refresh the form before starting.", 400);
        var configuration = new LoadConfiguration(request.Targets, request.HoldSeconds, request.SettleSeconds,
            request.JoinBatchSize, request.JoinIntervalSeconds, request.Seed, request.Thresholds, request.GraphicsEnabled);
        if (configuration.ValidationError() is { } error) return new(null, error, 400);
        var configurationJson = JsonSerializer.Serialize(configuration);

        await admission.WaitAsync(ct);
        FileStream? ownership = null;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var existing = await db.LoadRuns.AsNoTracking().SingleOrDefaultAsync(x => x.RequestKey == request.RequestKey, ct);
            if (existing is not null)
                return existing.BuildId == request.BuildId && existing.ConfigurationJson == configurationJson
                    ? new(existing.Id, null)
                    : new(existing.Id, "This request already belongs to a different configuration.", 409);
            if (shutdown.IsCancellationRequested) return new(null, "The dashboard is shutting down.", 503);
            if (!worker.IsCompleted) return new(activeId, "A load test already owns the players.", 409);
            ownership = OpenOwnership(db);
            if (ownership is null) return new(null, "A dashboard already owns the unattended test slot.", 409);
            await ReconcileAsync(db, ct);
            if (await db.LoadRuns.AnyAsync(run => run.State != "Finished", ct))
                return new(null, "Cleanup from an earlier load test is pending.", 409);

            var build = await db.UnityBuilds.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.BuildId, ct);
            if (build is null || build.State != "Succeeded" || build.ActiveTarget != "StandaloneWindows64")
                return new(null, "Select a successful Windows build.", 400);
            var limit = StreamingArtifactValidator.LoadPlayerLimit(build);
            if (limit is not { } maximum || maximum < 2)
                return new(null, "Build the Windows KCP arena with the load adapter enabled.", 400);
            if (configuration.Targets[^1] > maximum)
                return new(null, $"The build advertises a configured limit of {maximum} players. Requested peak: {configuration.Targets[^1]}.", 400);

            var run = new LoadRun { RequestKey = request.RequestKey, BuildId = build.Id, ProjectId = build.ProjectId,
                ConfigurationJson = configurationJson, ReportJson = JsonSerializer.Serialize(LoadMeasurement.EmptyReport(configuration)) };
            db.LoadRuns.Add(run);
            await db.SaveChangesAsync(ct);

            runCancellation?.Dispose();
            runCancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            activeId = run.Id;
            worker = ObserveAsync(run.Id, configuration, origin, ownership, runCancellation.Token);
            ownership = null;
            return new(run.Id, null);
        }
        finally
        {
            ownership?.Dispose();
            admission.Release();
        }
    }

    public async Task<bool> CancelAsync(string id, CancellationToken ct, bool waitForCleanup = false)
    {
        await admission.WaitAsync(ct);
        Task ownedWorker;
        try
        {
            if (id != activeId || worker.IsCompleted) return false;
            runCancellation?.Cancel();
            ownedWorker = worker;
        }
        finally { admission.Release(); }
        if (waitForCleanup) await ownedWorker.WaitAsync(ct);
        return true;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        await shutdown.CancelAsync();
        await admission.WaitAsync(ct);
        Task outstanding;
        try { outstanding = worker; }
        finally { admission.Release(); }
        await outstanding.WaitAsync(ct);
    }

    private async Task ObserveAsync(string id, LoadConfiguration configuration, string origin,
        FileStream ownership, CancellationToken ct)
    {
        using var lease = ownership;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var run = await db.LoadRuns.SingleAsync(x => x.Id == id);
        var measurement = new LoadMeasurement(db, run, configuration, supervisor);
        try
        {
            await measurement.RunAsync(origin, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            run.Verdict = shutdown.IsCancellationRequested ? "Interrupted" : "Cancelled";
            run.StopReason = shutdown.IsCancellationRequested ? "Dashboard shutting down." : "Cancelled by operator.";
        }
        catch (Exception error)
        {
            run.Verdict = "Failed";
            run.StopReason = SoakPlayerLogCapture.Sanitize(error.Message);
            run.LimitSource = error is LoadLimitException limit ? limit.SourceName : "Undetermined";
            logger.LogWarning(error, "Load run {RunId} stopped", id);
        }
        finally
        {
            try
            {
                run.State = "CleaningUp";
                measurement.SaveReport();
                await db.SaveChangesAsync();
            }
            catch (Exception error) { logger.LogError(error, "Could not save load run {RunId} before cleanup", id); }

            try
            {
                var stopped = await supervisor.StopLoadAsync(id, CancellationToken.None);
                await measurement.SaveCleanupAsync(stopped);
            }
            catch (Exception error) { logger.LogError(error, "Cleanup could not be confirmed for load run {RunId}", id); }
        }
    }

    private static FileStream? OpenOwnership(ApplicationDbContext db)
    {
        var path = db.Database.GetDbConnection().DataSource + ".soak.lock";
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) when (error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021)) { return null; }
    }

    private static async Task ReconcileAsync(ApplicationDbContext db, CancellationToken ct)
    {
        var interrupted = await db.LoadRuns.Where(run => run.State != "Finished").ToListAsync(ct);
        foreach (var run in interrupted)
        {
            var report = JsonSerializer.Deserialize<LoadReport>(run.ReportJson)!;
            var participants = report.Participants.Select(player =>
                player with { Cleanup = ProcessCouldRemain(player) ? "Exit unverified" : "No surviving recorded process" }).ToArray();
            var pending = participants.Any(player => player.Cleanup == "Exit unverified");
            run.State = pending ? "CleaningUp" : "Finished";
            run.CleanupOutcome = pending ? "Pending" : "Recovery confirmed";
            run.FinishedUtc = pending ? null : DateTime.UtcNow;
            if (string.IsNullOrEmpty(run.Verdict)) run.Verdict = "Interrupted";
            if (string.IsNullOrEmpty(run.StopReason)) run.StopReason = "Dashboard restarted before the run finished.";
            run.ReportJson = JsonSerializer.Serialize(report with { Participants = participants });
        }
        if (interrupted.Count > 0) await db.SaveChangesAsync(ct);
    }

    private static bool ProcessCouldRemain(LoadParticipantResult player)
    {
        if (player.ProcessId is not int id || player.Cleanup == "Exited") return false;
        try
        {
            using var process = Process.GetProcessById(id);
            // A historical PID is evidence for reconciliation only. The process job owns termination.
            return !process.HasExited && (player.ProcessStartedUtc is null ||
                Math.Abs((process.StartTime.ToUniversalTime() - player.ProcessStartedUtc.Value).TotalMilliseconds) < 2);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; }
    }
}

internal sealed class LoadLimitException(string message, string sourceName) : InvalidOperationException(message)
{
    public string SourceName { get; } = sourceName;
}
