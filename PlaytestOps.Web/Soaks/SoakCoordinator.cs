using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Comparisons;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Streaming;

namespace PlaytestOps.Web.Soaks;

public sealed record SoakRequest(string RequestKey, string BuildId, int PlayerCount, int DurationMinutes,
    int Seed, SoakThresholds Thresholds, bool GraphicsEnabled = false);
public sealed record SoakStartResult(string? RunId, string? Error, int Status = 200);

public sealed class SoakCoordinator(IServiceScopeFactory scopes, StreamingSupervisor supervisor,
    ILogger<SoakCoordinator> logger) : IHostedService
{
    private readonly SemaphoreSlim admission = new(1, 1);
    private readonly CancellationTokenSource shutdown = new();
    private CancellationTokenSource? cancelRun;
    private string? activeId;
    private Task worker = Task.CompletedTask;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        using var ownership = TryAcquireOwnership(db);
        if (ownership is not null) await ReconcileAsync(db, cancellationToken);
    }

    // Coordinate dashboard instances sharing one SQLite file. An OS lock disappears on crash.
    private static FileStream? TryAcquireOwnership(ApplicationDbContext db)
    {
        var path = db.Database.GetDbConnection().DataSource + ".soak.lock";
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) when (ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021)) { return null; }
    }

    private static async Task ReconcileAsync(ApplicationDbContext db, CancellationToken ct,
        string reason = "Dashboard restarted before the run finished.")
    {
        var interrupted = await db.SoakRuns.Where(r => r.State != "Finished").ToListAsync(ct);
        foreach (var run in interrupted)
        {
            var players = await db.SoakParticipants.Where(p => p.RunId == run.Id).ToListAsync(ct);
            var pending = false;
            foreach (var player in players)
            {
                if (player.ExitedUtc.HasValue) continue;
                if (player.ProcessId is not int pid) { player.CleanupOutcome = "No recorded process"; continue; }
                try
                {
                    using var process = Process.GetProcessById(pid);
                    // PID reuse is normal. A historical record never authorizes terminating a process.
                    if (!process.HasExited && (player.ProcessStartedUtc == null ||
                        Math.Abs((process.StartTime.ToUniversalTime() - player.ProcessStartedUtc.Value).TotalMilliseconds) < 2))
                    {
                        pending = true;
                        player.CleanupOutcome = "Awaiting owned process exit";
                        continue;
                    }
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { pending = true; player.CleanupOutcome = "Exit unverified"; continue; }
                player.CleanupOutcome = "Exit confirmed after restart";
                player.ExitedUtc = DateTime.UtcNow;
            }
            run.State = pending ? "CleaningUp" : "Finished";
            run.CleanupOutcome = pending ? "Pending" : run.CleanupOutcome == "Released" ? "Released" : "Recovery confirmed";
            run.FinishedUtc = pending ? null : DateTime.UtcNow;
            if (string.IsNullOrEmpty(run.ReportJson))
            {
                run.Verdict = "Interrupted";
                run.StopReason = reason;
                var samples = await db.SoakSamples.AsNoTracking().Where(s => s.RunId == run.Id).ToListAsync(ct);
                run.ReportJson = JsonSerializer.Serialize(SoakReport.Build(run, samples) with { Verdict = run.Verdict });
            }
        }
        if (interrupted.Count > 0) await db.SaveChangesAsync(ct);
    }

    public async Task<SoakStartResult> RequestAsync(SoakRequest request, string origin, CancellationToken ct)
    {
        if (!Guid.TryParseExact(request.RequestKey, "N", out _) || !Guid.TryParseExact(request.BuildId, "N", out _))
            return new(null, "Select an approved build and refresh the form before starting.", 400);
        if (request.PlayerCount is < 2 or > 4 || request.DurationMinutes is < 5 or > 120)
            return new(null, "Choose 2–4 total players and a duration of 5–120 minutes.", 400);
        if (request.Thresholds.ValidationError() is { } invalid) return new(null, invalid, 400);
        await admission.WaitAsync(ct);
        FileStream? ownership = null;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var existing = await db.SoakRuns.AsNoTracking().SingleOrDefaultAsync(r => r.RequestKey == request.RequestKey, ct);
            if (existing is not null)
            {
                if (existing.BuildId != request.BuildId || existing.PlayerCount != request.PlayerCount ||
                    existing.DurationMinutes != request.DurationMinutes || existing.Seed != request.Seed ||
                    existing.GraphicsEnabled != request.GraphicsEnabled ||
                    existing.ThresholdsJson != request.Thresholds.ToJson())
                    return new(existing.Id, "This start request already belongs to a different configuration.", 409);
                return new(existing.Id, null);
            }
            if (shutdown.IsCancellationRequested) return new(null, "The dashboard is shutting down.", 503);
            if (!worker.IsCompleted) return new(activeId, "A soak run already owns the players.", 409);
            ownership = TryAcquireOwnership(db);
            if (ownership is null) return new(null, "Another dashboard is managing a soak run in this database.", 409);
            await ReconcileAsync(db, ct);
            var pending = await db.SoakRuns.AsNoTracking().FirstOrDefaultAsync(r => r.State != "Finished", ct);
            if (pending is not null) return new(pending.Id, "Cleanup is pending for the previous run.", 409);
            var build = await db.UnityBuilds.AsNoTracking().SingleOrDefaultAsync(b => b.Id == request.BuildId, ct);
            if (build is null || build.State != "Succeeded" || build.ActiveTarget != "StandaloneWindows64" ||
                !StreamingArtifactValidator.SupportsLaunchProfile(build, StreamingSupervisor.SoakProfile))
                return new(null, "Select a successful Windows build that includes the arena soak adapter.", 400);
            var run = new SoakRun { RequestKey = request.RequestKey, BuildId = build.Id, ProjectId = build.ProjectId,
                PlayerCount = request.PlayerCount, DurationMinutes = request.DurationMinutes, Seed = request.Seed, GraphicsEnabled = request.GraphicsEnabled,
                ThresholdsJson = request.Thresholds.ToJson(), MachineSetupJson = JsonSerializer.Serialize(MachineSetup.Capture()) };
            run.GroupId = run.Id;
            db.SoakRuns.Add(run);
            await db.SaveChangesAsync(ct);
            var launch = await supervisor.StartSoakAsync(run.Id, build.Id, run.PlayerCount, run.Seed, origin, shutdown.Token, run.GraphicsEnabled);
            if (launch.Error is not null)
            {
                run.State = "Finished";
                run.FinishedUtc = DateTime.UtcNow;
                run.Verdict = "Failed";
                run.StopReason = launch.Error;
                run.ReportJson = JsonSerializer.Serialize(SoakReport.Build(run, []) with { Verdict = run.Verdict });
                await db.SaveChangesAsync(CancellationToken.None);
                if (launch.State?.GroupId == run.Id)
                    await new SoakMeasurement(db, run, supervisor).SaveCleanupAsync(await supervisor.StopSoakAsync(run.Id, CancellationToken.None));
                else
                {
                    run.CleanupOutcome = "Launch rejected";
                    await db.SaveChangesAsync(CancellationToken.None);
                }
                return new(run.Id, launch.Error, launch.StatusCode);
            }
            cancelRun?.Dispose();
            cancelRun = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            activeId = run.Id;
            worker = ObserveAsync(run.Id, ownership, cancelRun.Token);
            ownership = null;
            return new(run.Id, null);
        }
        finally { ownership?.Dispose(); admission.Release(); }
    }

    public async Task<bool> CancelAsync(string id, CancellationToken ct, bool waitForCleanup = false)
    {
        await admission.WaitAsync(ct);
        Task ownedWorker;
        try
        {
            if (id != activeId || worker.IsCompleted) return false;
            cancelRun?.Cancel();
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

    private async Task ObserveAsync(string id, FileStream ownership, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var run = await db.SoakRuns.SingleAsync(r => r.Id == id);
            var session = new SoakMeasurement(db, run, supervisor);
            string? overrideVerdict = null;
            try { await session.MeasureAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                overrideVerdict = shutdown.IsCancellationRequested ? "Interrupted" : "Cancelled";
                run.StopReason = shutdown.IsCancellationRequested ? "Dashboard shutting down." : "Cancelled by operator.";
            }
            catch (Exception error)
            {
                overrideVerdict = "Failed";
                run.StopReason = error.Message;
                logger.LogWarning(error, "Soak {RunId} measurement stopped", id);
            }
            try
            {
                run.State = "Finalizing";
                var samples = await db.SoakSamples.AsNoTracking().Where(s => s.RunId == id).ToListAsync();
                var report = SoakReport.Build(run, samples);
                run.Verdict = overrideVerdict ?? report.Verdict;
                run.ReportJson = JsonSerializer.Serialize(report with { Verdict = run.Verdict });
                await db.SaveChangesAsync();
                run.State = "CleaningUp";
                await db.SaveChangesAsync();
            }
            finally
            {
                var stopped = await supervisor.StopSoakAsync(id, CancellationToken.None);
                await session.SaveCleanupAsync(stopped);
            }
        }
        catch (Exception error)
        {
            logger.LogError(error, "Could not finish soak {RunId}", id);
            await supervisor.StopSoakAsync(id, CancellationToken.None);
            // Use a fresh context when a failed save left the original transaction unusable.
            await using var fallback = scopes.CreateAsyncScope();
            var db = fallback.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await ReconcileAsync(db, CancellationToken.None, "Measurement was interrupted while saving the report.");
        }
        finally { ownership.Dispose(); }
    }
}
