using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Streaming;
using PlaytestOps.Web.Workloads;

namespace PlaytestOps.Web.Pipelines;

internal static class PipelineEndpoints
{
    public static void MapPipelines(this WebApplication app)
    {
        var routes = app.MapGroup("/api/pipelines");
        routes.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var write = !HttpMethods.IsGet(http.Request.Method);
            if (!StreamingEndpoints.BrowserRequest(http, requireOrigin: write))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (write)
            {
                try { await http.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(http); }
                catch (AntiforgeryValidationException) { return Results.BadRequest(new { error = "Invalid request token." }); }
            }
            return await next(context);
        });
        routes.MapGet("", async (ApplicationDbContext db, PipelineSettings settings, CancellationToken ct) =>
        {
            var bindings = settings.Bindings.Select(b => new { b.Id, b.ProjectId, b.Repository, b.Branches, identity = PipelineSettings.Identity(b) });
            var rules = (await db.Set<PipelineRuleRecord>().AsNoTracking().OrderBy(r => r.Name).ToListAsync(ct))
                .Select(r => new { r.Id, r.Name, r.BindingId, r.Branch, r.Enabled, steps = r.ReadPlan(), r.Cursor, r.ScanError });
            var runs = await db.Set<PipelineRunRecord>().AsNoTracking().OrderByDescending(r => r.CreatedUtc).Take(100)
                .Select(r => new { r.Id, r.RuleId, r.RuleName, r.BindingId, r.Branch, r.Revision, r.Status, r.CreatedUtc, r.StartedUtc, r.FinishedUtc }).ToListAsync(ct);
            var profiles = await WorkloadProfiles.ListAsync(db, null, ct);
            return Results.Ok(new { bindings, rules, runs, profiles });
        });
        routes.MapPost("/rules", (PipelineRuleInput input, ApplicationDbContext db, PipelineSettings settings,
            IPipelineSource source, CancellationToken ct) => Save(null, input, db, settings, source, ct));
        routes.MapPut("/rules/{id}", (string id, PipelineRuleInput input, ApplicationDbContext db, PipelineSettings settings,
            IPipelineSource source, CancellationToken ct) => Save(id, input, db, settings, source, ct));
        routes.MapGet("/runs/{id}", async (string id, ApplicationDbContext db, PipelineSettings settings, CancellationToken ct) =>
        {
            var r = await db.Set<PipelineRunRecord>().AsNoTracking().Include(x => x.Steps).SingleOrDefaultAsync(x => x.Id == id, ct);
            if (r == null) return Results.NotFound();
            var steps = r.Steps.OrderBy(s => s.Ordinal).Select(s =>
            {
                var evidence = PipelineEvidence.Files(settings, id, s.Id).Select(name => new { name, url = PipelineEvidence.Url(id, s.Id, name) }).ToArray();
                var definition = s.ReadStep();
                return new { s.Id, s.Kind, s.Status, s.Message, reportUrl = s.ReportUrl ?? evidence.FirstOrDefault()?.url,
                    evidence, s.BuildId, s.ExpectedTarget, s.TargetRevision, s.StartedUtc, s.FinishedUtc,
                    definition.Target, definition.Filter, definition.Profile };
            });
            return Results.Ok(new { r.Id, r.RuleId, r.RuleName, r.BindingId, r.BindingIdentity, r.Branch, r.Revision, r.Status, r.CreatedUtc,
                r.StartedUtc, r.FinishedUtc, r.Message, steps });
        });
        routes.MapGet("/runs/{id}/evidence/{stepId}/{name}", async (string id, string stepId, string name,
            ApplicationDbContext db, PipelineSettings settings, CancellationToken ct) =>
        {
            if (!await db.Set<PipelineStepRecord>().AnyAsync(s => s.RunId == id && s.Id == stepId, ct)
                || !PipelineEvidence.Files(settings, id, stepId).Contains(name)) return Results.NotFound();
            return Results.File(Path.Combine(settings.StepDirectory(id, stepId), name), "text/plain; charset=utf-8",
                enableRangeProcessing: true);
        });
    }

    private static async Task<IResult> Save(string? id, PipelineRuleInput input, ApplicationDbContext db,
        PipelineSettings settings, IPipelineSource source, CancellationToken ct)
    {
        var binding = settings.Find(input.BindingId);
        var error = PipelineSettings.Validate(input, binding);
        if (error != null) return Results.BadRequest(new { error });
        var rule = id == null ? new PipelineRuleRecord() : await db.Set<PipelineRuleRecord>().FindAsync([id], ct);
        if (rule == null) return Results.NotFound();
        var identity = PipelineSettings.Identity(binding!);
        bool changedScope = rule.BindingIdentity != identity || rule.Branch != input.Branch;
        if (id != null && changedScope && await db.Set<PipelineRunRecord>().AnyAsync(r => r.RuleId == id &&
            (r.Status == "Queued" || r.Status == "Waiting" || r.Status == "Running"), ct))
            return Results.Conflict(new { error = "Finish outstanding runs before changing a rule's source." });
        if (changedScope) rule.Cursor = null;
        if (input.Enabled && rule.Cursor == null)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                rule.Cursor = await source.HeadAsync(binding!, input.Branch, budget.Token);
                if (rule.Cursor < 0) throw new InvalidOperationException("Branch head is unavailable.");
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { return Results.Json(new { error = e.Message }, statusCode: 503); }
        }
        rule.Name = input.Name.Trim();
        rule.BindingId = input.BindingId;
        rule.BindingIdentity = identity;
        rule.Branch = input.Branch;
        rule.Enabled = input.Enabled;
        rule.Plan = JsonSerializer.Serialize(input.Steps);
        rule.ScanError = null;
        rule.Version++;
        if (id == null) db.Add(rule);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return Results.Conflict(new { error = "Rule or cursor changed. Refresh and retry." }); }
        return Results.Ok(new { rule.Id });
    }
}
