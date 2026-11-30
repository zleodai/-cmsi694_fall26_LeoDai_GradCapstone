using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Data;

namespace PlaytestOps.Web.Pipelines;

// Some installations ran the earlier ChangesetAutomation migration on a sibling release branch.
// The historical schema is left intact so its attempt records, evidence and foreign keys survive.
internal static class LegacyMonitorImport
{
    private sealed record LegacyTest(string MonitorId, string ProjectId, string BindingId, string HostId,
        string RepositoryKey, string RepositoryName, string Branch, bool Enabled, long? Cursor,
        string? Mode, string? FullName, bool HasCatalogMatch);

    public static async Task ImportAsync(ApplicationDbContext db, PipelineSettings settings, CancellationToken ct)
    {
        if (settings.Bindings.Count == 0) return;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var exists = await db.Database.SqlQueryRaw<int>(
            "SELECT COUNT(*) AS Value FROM sqlite_master WHERE type='table' AND name='AutomationMonitor'").SingleAsync(ct);
        if (exists == 0) return;
        var rows = await db.Database.SqlQueryRaw<LegacyTest>("""
            SELECT m.Id MonitorId, m.ProjectId, s.WorkspaceBindingId BindingId, w.HostId, w.RepositoryKey,
                   w.RepositoryName, s.BranchKey Branch, m.Enabled, s.CursorChangesetNumber Cursor,
                   t.Mode, p.FullName, (p.Id IS NOT NULL) HasCatalogMatch
            FROM AutomationMonitor m JOIN AutomationScope s ON m.ScopeId=s.Id AND s.ProjectId=m.ProjectId
            JOIN AutomationWorkspace w ON w.Id=s.WorkspaceBindingId AND w.RepositoryKey=s.RepositoryKey AND w.ProjectId=m.ProjectId
            LEFT JOIN AutomationMonitorTest t ON t.MonitorId=m.Id
            LEFT JOIN Playtests p ON p.Id=t.PlaytestId AND p.ProjectId=m.ProjectId AND p.UniqueName=t.UniqueName
                AND p.Assembly=t.Assembly AND p.Mode=t.Mode
            ORDER BY m.Id,t.Ordinal
            """).ToListAsync(ct);
        foreach (var group in rows.GroupBy(row => row.MonitorId))
        {
            var row = group.First();
            var b = settings.Find(row.BindingId);
            var slash = row.RepositoryKey.LastIndexOf('/');
            if (b == null || b.ProjectId != row.ProjectId || !b.Branches.Contains(row.Branch)
                || !string.Equals(row.HostId, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
                || slash < 1 || !string.Equals(b.Repository, row.RepositoryName + "@" + row.RepositoryKey[..slash], StringComparison.OrdinalIgnoreCase))
                continue;
            var id = "legacy-" + row.MonitorId;
            var existing = await db.Set<PipelineRuleRecord>().SingleOrDefaultAsync(r => r.Id == id, ct);
            if (existing != null)
            {
                // Check the saved plan from earlier imports, so later operator edits take precedence.
                var saved = existing.ReadPlan();
                if (saved.Length > 0 && existing.BindingId == b.Id && existing.Branch == row.Branch &&
                    PipelineSettings.Validate(new(existing.Name, b.Id, existing.Branch, existing.Enabled, saved), b) is string savedError)
                    BlockImport(existing, savedError);
                continue;
            }
            var rule = new PipelineRuleRecord
            {
                Id = id, Name = "Changeset monitor " + row.Branch, BindingId = b.Id,
                BindingIdentity = PipelineSettings.Identity(b), Branch = row.Branch,
                Enabled = row.Enabled, Cursor = row.Cursor
            };
            var plan = group.Select(t => new PipelineStep(t.Mode ?? "", Filter: t.FullName)).ToArray();
            var error = group.Any(t => !t.HasCatalogMatch || t.Mode is not ("EditMode" or "PlayMode"))
                ? "A selection has no matching Edit Mode or Play Mode test in the project catalog."
                : PipelineSettings.Validate(new(rule.Name, b.Id, row.Branch, row.Enabled, plan), b);
            if (error == null) rule.Plan = JsonSerializer.Serialize(plan);
            else BlockImport(rule, error);
            db.Add(rule);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private static void BlockImport(PipelineRuleRecord rule, string reason)
    {
        rule.Enabled = false;
        rule.Plan = "[]";
        rule.ScanError = $"Legacy test selection requires review. {reason} Choose the replacement test steps before enabling this rule. The original selections remain in the legacy monitor.";
        rule.Version++;
    }
}
