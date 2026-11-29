using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Data;

namespace PlaytestOps.Web.Pipelines;

public sealed class PipelineRunner(IServiceScopeFactory scopes, PipelineSettings settings,
    IPipelineSource source, IPipelineActions actions, ILogger<PipelineRunner> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (await RunNextAsync(ct)) continue;
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { logger.LogError(e, "Pipeline queue could not advance."); }
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    internal async Task<bool> RunNextAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var candidates = await (from r in db.Set<PipelineRunRecord>()
                                join rule in db.Set<PipelineRuleRecord>() on r.RuleId equals rule.Id
                                where r.Status == "Running" || rule.Enabled && (r.Status == "Queued" || r.Status == "Waiting")
                                orderby r.CreatedUtc, r.Revision, r.Id
                                select new { r.Id, r.BindingId }).ToListAsync(ct);
        var busy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            var b = settings.Find(candidate.BindingId);
            var workspace = b == null ? candidate.BindingId : Path.TrimEndingDirectorySeparator(Path.GetFullPath(b.Workspace));
            if (!busy.Add(workspace)) continue;
            using var lease = TryLease(workspace);
            if (lease == null) continue;
            var run = await db.Set<PipelineRunRecord>().Include(r => r.Steps).SingleAsync(r => r.Id == candidate.Id, ct);
            if (run.Status is not ("Queued" or "Running" or "Waiting")) continue;
            if (run.Status != "Running" && !await db.Set<PipelineRuleRecord>().AnyAsync(r => r.Id == run.RuleId && r.Enabled, ct)) continue;
            if (b == null || PipelineSettings.Identity(b) != run.BindingIdentity)
                Finish(run, "Interrupted", "The configured workspace binding changed.");
            else
                await ExecuteRun(db, run, b, ct);
            await db.SaveChangesAsync(ct);
            return true;
        }
        return false;
    }

    private static FileStream? TryLease(string workspace)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(workspace.ToUpperInvariant())));
        var path = Path.Combine(Path.GetTempPath(), "PlaytestOps-pipeline-" + hash + ".lock");
        try { return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33 or 11) { return null; }
    }

    private async Task ExecuteRun(ApplicationDbContext db, PipelineRunRecord run, PipelineBinding b, CancellationToken ct)
    {
        var ordered = run.Steps.OrderBy(s => s.Ordinal).ToArray();
        var current = ordered.FirstOrDefault(s => s.Status == "Running");
        if (current != null && current.Kind != "Promote")
        {
            Finish(run, "Interrupted", "The service stopped before the active gate recorded its outcome.");
            return;
        }
        run.Status = "Running";
        run.StartedUtc ??= DateTime.UtcNow;
        var promotion = ordered.SingleOrDefault(s => s.Kind == "Promote");
        if (promotion != null && promotion.ExpectedTarget == null)
        {
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(TimeSpan.FromMinutes(2));
                promotion.ExpectedTarget = await source.HeadAsync(b, promotion.ReadStep().Target!, budget.Token);
                if (promotion.ExpectedTarget < 0) throw new InvalidOperationException("Promotion target has no verified head.");
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { Finish(run, "Failed", e.Message); return; }
        }
        await db.SaveChangesAsync(ct);
        string? build = null;
        foreach (var record in ordered)
        {
            if (record.Status == "Passed")
            {
                if (record.Kind == "Build") build = record.BuildId;
                continue;
            }
            if (record.Status is not ("Queued" or "Running"))
            {
                Finish(run, "Interrupted", "An earlier gate lacks a passing outcome.");
                return;
            }
            bool recoveringPromotion = record.Status == "Running";
            record.Status = "Running";
            record.StartedUtc ??= DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            var step = record.ReadStep();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(settings.ActionTimeout);
            try
            {
                // A promotion already in flight can have committed before the service exited.
                // Its adapter checks the operation ID before any workspace preparation or new mutation.
                if (!recoveringPromotion)
                    await source.PrepareAsync(b, run.Branch, run.Revision, budget.Token);
                if (record.Kind == "Promote")
                {
                    record.TargetRevision = await source.PromoteAsync(b, run.Branch, run.Revision,
                        step.Target!, record.ExpectedTarget!.Value, record.Id, budget.Token);
                    if (record.TargetRevision <= record.ExpectedTarget) throw new InvalidOperationException("The destination did not advance.");
                    record.Message = $"Promoted {run.Branch}@{run.Revision} to {step.Target}@{record.TargetRevision}.";
                }
                else
                {
                    var evidence = settings.StepDirectory(run.Id, record.Id);
                    Directory.CreateDirectory(evidence);
                    var context = new PipelineActionContext(b, run.Branch, run.Revision, run.Id, record.Id, build, evidence);
                    var result = await actions.ExecuteAsync(step, context, budget.Token);
                    record.Message = result.Message;
                    record.BuildId = result.BuildId;
                    record.ReportUrl = PipelineEvidence.LocalReport(result.ReportUrl);
                    if (!result.Passed) { Finish(run, "Failed", result.Message); return; }
                    if (record.Kind == "Build")
                        build = result.BuildId ?? throw new InvalidOperationException("The build gate supplied no artifact.");
                }
                budget.Token.ThrowIfCancellationRequested();
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                var message = e is OperationCanceledException ? "The step exceeded its configured deadline." : e.Message;
                logger.LogWarning(e, "Pipeline run {Run} step {Step} failed", run.Id, record.Id);
                Finish(run, "Failed", message);
                return;
            }
            record.Status = "Passed";
            record.FinishedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        Finish(run, "Passed", $"All {ordered.Length} steps passed for {run.Branch}@{run.Revision}.");
    }

    private static void Finish(PipelineRunRecord run, string status, string message)
    {
        run.Status = status;
        run.Message = message;
        run.FinishedUtc = DateTime.UtcNow;
        foreach (var s in run.Steps.Where(s => s.Status is "Running" or "Queued"))
        {
            s.Message = s.Status == "Running" ? message : $"Skipped. {message}";
            s.Status = s.Status == "Running" ? status : "Skipped";
            s.FinishedUtc = run.FinishedUtc;
        }
    }
}
