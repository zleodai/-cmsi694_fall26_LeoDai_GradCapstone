using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Data;

namespace PlaytestOps.Web.Pipelines;

public sealed class PipelineDetection(IServiceScopeFactory scopes, PipelineSettings settings,
    IPipelineSource source, ILogger<PipelineDetection> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        bool imported = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                if (!imported)
                {
                    await LegacyMonitorImport.ImportAsync(db, settings, ct);
                    imported = true;
                }
                var ids = await db.Set<PipelineRuleRecord>().Where(r => r.Enabled).Select(r => r.Id).ToListAsync(ct);
                foreach (var id in ids)
                {
                    db.ChangeTracker.Clear();
                    var rule = await db.Set<PipelineRuleRecord>().SingleAsync(r => r.Id == id, ct);
                    if (!rule.Enabled) continue;
                    try
                    {
                        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        budget.CancelAfter(TimeSpan.FromMinutes(2));
                        await ScanAsync(db, rule, budget.Token);
                    }
                    catch (DbUpdateConcurrencyException) { /* The next scan reads the latest cursor and plan. */ }
                    catch (Exception e) when (!ct.IsCancellationRequested)
                    {
                        logger.LogWarning(e, "Could not scan pipeline {Rule}", id);
                        db.ChangeTracker.Clear();
                        await db.Set<PipelineRuleRecord>().Where(r => r.Id == id && r.Version == rule.Version)
                            .ExecuteUpdateAsync(u => u.SetProperty(r => r.ScanError, e.Message), ct);
                    }
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { logger.LogError(e, "Pipeline detection failed."); }
            await Task.Delay(settings.PollInterval, ct);
        }
    }

    internal async Task ScanAsync(ApplicationDbContext db, PipelineRuleRecord rule, CancellationToken ct)
    {
        var b = settings.Find(rule.BindingId);
        if (b == null || PipelineSettings.Identity(b) != rule.BindingIdentity)
            throw new InvalidOperationException("The registered binding changed. Review and save the rule.");
        var head = await source.HeadAsync(b, rule.Branch, ct);
        if (head < 0 || head < rule.Cursor) throw new InvalidOperationException("Branch head moved behind the saved cursor.");
        if (rule.Cursor is long after && after < head)
        {
            var active = await db.Set<PipelineRunRecord>().CountAsync(r => r.RuleId == rule.Id &&
                (r.Status == "Queued" || r.Status == "Running" || r.Status == "Waiting"), ct);
            if (active >= 1000) return;
            var feed = await source.ChangesAsync(b, rule.Branch, after, ct);
            var changes = feed.Where(c => c.Number <= head).OrderBy(c => c.Number).Take(Math.Min(1000 - active, 100)).ToList();
            if (changes.Count == 0) throw new InvalidOperationException("The source returned an incomplete branch history.");
            foreach (var change in changes)
            {
                if (change.Number <= rule.Cursor || change.Branch != rule.Branch)
                    throw new InvalidOperationException("The source returned inconsistent branch history.");
                var run = new PipelineRunRecord { RuleId = rule.Id, RuleName = rule.Name, BindingId = b.Id,
                    BindingIdentity = rule.BindingIdentity, Branch = rule.Branch, Revision = change.Number };
                foreach (var step in rule.ReadPlan())
                    run.Steps.Add(new PipelineStepRecord { Ordinal = run.Steps.Count, Kind = step.Kind, Definition = JsonSerializer.Serialize(step) });
                db.Add(run);
                rule.Cursor = change.Number;
            }
        }
        else if (rule.Cursor == null) rule.Cursor = head;
        else if (rule.ScanError == null) return;
        rule.ScanError = null;
        rule.Version++;
        // EF commits cursor, immutable plan and all queued work in one transaction.
        await db.SaveChangesAsync(ct);
    }
}
