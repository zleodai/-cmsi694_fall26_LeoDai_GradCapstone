using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Pipelines;

var scratch = Directory.CreateTempSubdirectory("PlaytestOps-rules-").FullName;
try { await Check(scratch, args.SingleOrDefault()); }
finally { SqliteConnection.ClearAllPools(); Directory.Delete(scratch, recursive: true); }

static async Task Check(string scratch, string? legacyFile)
{
    var database = Path.Combine(scratch, "test.sqlite");
    if (legacyFile != null)
    {
        using var sourceDb = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = legacyFile, Mode = SqliteOpenMode.ReadOnly }.ToString());
        using var copy = new SqliteConnection("Data Source=" + database);
        sourceDb.Open();
        copy.Open();
        sourceDb.BackupDatabase(copy);
    }
    var host = WebApplication.CreateBuilder();
    host.Logging.ClearProviders();
    host.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Pipelines:EvidenceRoot"] = Path.Combine(scratch, "evidence"),
        ["Pipelines:Bindings:0:Id"] = "qualification",
        ["Pipelines:Bindings:0:ProjectId"] = "91d37da0b4884b6c887d52d0e83701f1",
        ["Pipelines:Bindings:0:Repository"] = "LDAI41Qualification20261118@localhost:8084",
        ["Pipelines:Bindings:0:Workspace"] = scratch, ["Pipelines:Bindings:0:UnityExe"] = Path.Combine(scratch, "Unity.exe"),
        ["Pipelines:Bindings:0:Branches:0"] = "/main", ["Pipelines:Bindings:0:Branches:1"] = "/main/staging",
        ["Pipelines:Bindings:0:Branches:2"] = "/main/prod"
    });
    var source = new SourceFake();
    var actions = new ActionFake();
    host.Services.AddSingleton<IPipelineSource>(source);
    host.Services.AddSingleton<IPipelineActions>(actions);
    host.Services.AddSingleton<PipelineSettings>();
    host.Services.AddSingleton<PipelineDetection>();
    host.Services.AddSingleton<PipelineRunner>();
    host.Services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite("Data Source=" + database));
    await using var app = host.Build();
    var runner = app.Services.GetRequiredService<PipelineRunner>();
    var scanner = app.Services.GetRequiredService<PipelineDetection>();
    var settings = app.Services.GetRequiredService<PipelineSettings>();
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    var ct = CancellationToken.None;
    await db.Database.MigrateAsync();
    if (legacyFile != null)
    {
        await LegacyMonitorImport.ImportAsync(db, settings, ct);
        await LegacyMonitorImport.ImportAsync(db, settings, ct);
        var old = await db.Set<PipelineRuleRecord>().SingleAsync();
        Require(!old.Enabled && old.Cursor == 13 && old.ReadPlan() is [{ Kind: "PlayMode", Filter: "PlaytestOps.Smoke.PlayModeSmokeTests.OtherPassingTest" },
            { Kind: "EditMode", Filter: "PlaytestOps.Qualification.ChangesetTests.ReleaseSignalMatchesRevision" }], "Import preserved selected catalog filters, disabled state and cursor.");
        Require(await db.Database.SqlQueryRaw<int>("SELECT count(*) AS Value FROM AutomationJob").SingleAsync() == 8 &&
            await db.Database.SqlQueryRaw<int>("SELECT count(*) AS Value FROM AutomationEvent").SingleAsync() == 93, "Original eight jobs and 93 events survive.");
    }
    var b = settings.Bindings.Single();
    await GateChecks.RunAsync(scratch, settings, b);
    foreach (var mode in new[] { "EditMode", "PlayMode" })
    {
        string? ValidateFilter(string? filter) =>
            PipelineSettings.Validate(new("test selection", b.Id, "/main", true, [new(mode, Filter: filter)]), b);
        string?[] invalid = [null, "", "   ", "-batchmode", "Suite.\"Test", "Suite.\nTest", new string('a', 1025)];
        Require(invalid.All(filter => ValidateFilter(filter) != null), $"{mode} rejects missing, unsafe and oversized filters.");
        Require(ValidateFilter("PlaytestOps.Qualification.ChangesetTests.ReleaseSignalMatchesRevision") == null
            && ValidateFilter(new string('a', 1024)) == null, $"{mode} accepts catalog filters and the 1024-character boundary.");
    }
    PipelineRuleRecord Rule(string branch, params PipelineStep[] plan) => new()
    {
        Name = branch, BindingId = b.Id, BindingIdentity = PipelineSettings.Identity(b), Enabled = true,
        Branch = branch, Cursor = 0, Plan = JsonSerializer.Serialize(plan)
    };
    var main = Rule("/main", new("EditMode", Filter: "Positive.Test"), new("Promote", "/main/staging"));
    var stage = Rule("/main/staging", new("Build"), new("Load"), new("Soak"), new("Promote", "/main/prod"));
    db.AddRange(main, stage);
    await db.SaveChangesAsync();
    Require(PipelineSettings.Validate(new("reverse", b.Id, stage.Branch, true, [new("Build"), new("Promote", "/main")]), b) != null,
        "A promotion cycle is rejected.");

    source.Advance(main.Branch, 1);
    async Task Scan(string id)
    {
        db.ChangeTracker.Clear();
        var rule = await db.Set<PipelineRuleRecord>().SingleAsync(r => r.Id == id);
        await scanner.ScanAsync(db, rule, ct);
    }
    async Task<PipelineRunRecord> Run(string ruleId, long revision)
    {
        db.ChangeTracker.Clear();
        return await db.Set<PipelineRunRecord>().Include(r => r.Steps).SingleAsync(r => r.RuleId == ruleId && r.Revision == revision);
    }
    await Scan(main.Id);
    await Scan(main.Id);
    Require(await db.Set<PipelineRunRecord>().CountAsync() == 1, "Repeated detection saves one run.");
    var queued = await Run(main.Id, 1);
    var edited = await db.Set<PipelineRuleRecord>().SingleAsync(r => r.Id == main.Id);
    edited.Name = "Renamed after detection";
    edited.Plan = JsonSerializer.Serialize(new PipelineStep[] { new("Style") });
    await db.SaveChangesAsync();
    var snapshot = await Run(main.Id, 1);
    Require(queued.Id == snapshot.Id && snapshot.RuleName == "/main" &&
        snapshot.Steps.OrderBy(s => s.Ordinal).Select(s => s.Kind).SequenceEqual(["EditMode", "Promote"]) &&
        snapshot.Steps.Single(s => s.Kind == "EditMode").ReadStep().Filter == "Positive.Test",
        "Editing a rule preserves the name, order and filter of an already queued run.");
    edited = await db.Set<PipelineRuleRecord>().SingleAsync(r => r.Id == main.Id);
    edited.Plan = main.Plan;
    await db.SaveChangesAsync();

    var running = runner.RunNextAsync(ct);
    await actions.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
    Require(!await runner.RunNextAsync(ct), "A second worker cannot enter the active workspace.");
    actions.Release.SetResult();
    await running;
    var first = await Run(main.Id, 1);
    Require(first.Status == "Passed" && first.Steps.Single(s => s.Kind == "Promote").TargetRevision == 2, "Main gates publish the tested revision.");
    await Scan(stage.Id);
    await runner.RunNextAsync(ct);
    Require((await Run(stage.Id, 2)).Status == "Passed" && source.Heads["/main/prod"] == 3
        && actions.BuildInputs.SequenceEqual(["pinned-build", "pinned-build"]), "Staging uses one build and promotes to Prod.");
    Require(source.Preparations.SequenceEqual(new long[] { 1, 1, 2, 2, 2, 2 }), "Every step pins its source revision.");

    source.Advance(main.Branch, 4);
    await Scan(main.Id);
    actions.BeforeGate = () => source.Advance(stage.Branch, 5);
    await runner.RunNextAsync(ct);
    Require((await Run(main.Id, 4)).Status == "Failed" && source.Heads[stage.Branch] == 5, "Destination drift blocks publication.");
    actions.BeforeGate = null;
    source.Advance(main.Branch, 6);
    await Scan(main.Id);
    actions.Pass = false;
    await runner.RunNextAsync(ct);
    Require((await Run(main.Id, 6)).Steps.Single(s => s.Kind == "Promote").Status == "Skipped", "Failed gates suppress promotion.");
    actions.Pass = true;

    source.Advance(main.Branch, 7);
    await Scan(main.Id);
    var interrupted = await Run(main.Id, 7);
    interrupted.Status = "Running";
    interrupted.Steps.First(s => s.Ordinal == 0).Status = "Running";
    await db.SaveChangesAsync();
    await runner.RunNextAsync(ct);
    Require((await Run(main.Id, 7)).Status == "Interrupted" && source.Heads[stage.Branch] == 5,
        "Restart cannot promote an interrupted gate.");

    source.Advance(main.Branch, 8);
    await Scan(main.Id);
    var replay = await Run(main.Id, 8);
    replay.Status = "Running";
    var published = replay.Steps.Single(s => s.Kind == "Promote");
    replay.Steps.Single(s => s.Kind == "EditMode").Status = "Passed";
    published.Status = "Running";
    published.ExpectedTarget = 5;
    await source.PromoteAsync(b, main.Branch, 8, stage.Branch, 5, published.Id, ct);
    await db.SaveChangesAsync();
    var before = source.Publications.Count;
    await runner.RunNextAsync(ct);
    Require((await Run(main.Id, 8)).Status == "Passed" && source.Publications.Count == before,
        "Restart reconciles a published operation using its saved ID.");

    var production = Rule("/main/prod", new PipelineStep("Style"));
    production.Cursor = null;
    db.Add(production);
    await db.SaveChangesAsync();
    await Scan(production.Id);
    var baseline = await db.Set<PipelineRuleRecord>().AsNoTracking().SingleAsync(r => r.Id == production.Id);
    Require(baseline.Cursor == source.Heads[production.Branch] &&
        !await db.Set<PipelineRunRecord>().AnyAsync(r => r.RuleId == production.Id),
        "First detection records the branch head without queueing historical changes.");

    // Keep the head at 201 while returning its history newest first.
    foreach (var revision in Enumerable.Range(100, 102).Reverse())
        source.Advance(production.Branch, revision);
    source.Heads[production.Branch] = 201;
    async Task<long[]> Revisions() => await db.Set<PipelineRunRecord>().Where(r => r.RuleId == production.Id)
        .OrderBy(r => r.Revision).Select(r => r.Revision).ToArrayAsync();

    await Scan(production.Id);
    var firstBatch = Enumerable.Range(100, 100).Select(n => (long)n);
    Require((await Revisions()).SequenceEqual(firstBatch), "Detection queues the oldest 100 revisions from an unordered backlog.");
    await Scan(production.Id);
    Require((await Revisions()).SequenceEqual(firstBatch.Concat([200L, 201L])),
        "The next scan resumes at the saved cursor without gaps or duplicate runs.");
}

static void Require(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
    Console.WriteLine("PASS " + message);
}

sealed class SourceFake : IPipelineSource
{
    public Dictionary<string, long> Heads { get; } = new() { ["/main"] = 0, ["/main/staging"] = 0, ["/main/prod"] = 0 };
    public Dictionary<string, long> Publications { get; } = [];
    public List<long> Preparations { get; } = [];
    private readonly List<PipelineChange> changes = [];
    public void Advance(string branch, long revision) { Heads[branch] = revision; changes.Add(new(revision, branch)); }
    public Task<long> HeadAsync(PipelineBinding b, string branch, CancellationToken ct) => Task.FromResult(Heads[branch]);
    public Task<IReadOnlyList<PipelineChange>> ChangesAsync(PipelineBinding b, string branch, long after, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PipelineChange>>(changes.Where(c => c.Branch == branch && c.Number > after).ToList());
    public Task PrepareAsync(PipelineBinding b, string branch, long revision, CancellationToken ct)
    {
        if (!changes.Contains(new(revision, branch))) throw new Exception("Unknown changeset.");
        Preparations.Add(revision);
        return Task.CompletedTask;
    }
    public Task<long> PromoteAsync(PipelineBinding b, string source, long revision, string target, long expected, string id, CancellationToken ct)
    {
        if (Publications.TryGetValue(id, out var existing)) return Task.FromResult(existing);
        if (Heads[target] != expected) throw new InvalidOperationException("Stale destination.");
        var next = Heads.Values.Max() + 1;
        Advance(target, next);
        Publications.Add(id, next);
        return Task.FromResult(next);
    }
}

sealed class ActionFake : IPipelineActions
{
    public bool Pass = true;
    public Action? BeforeGate;
    public TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public List<string?> BuildInputs = [];
    public async Task<PipelineActionResult> ExecuteAsync(PipelineStep step, PipelineActionContext context, CancellationToken ct)
    {
        Entered.TrySetResult();
        await Release.Task.WaitAsync(ct);
        BeforeGate?.Invoke();
        if (step.Kind is "Load" or "Soak") BuildInputs.Add(context.BuildId);
        return new(Pass, "Fake gate", step.Kind == "Build" ? "pinned-build" : null);
    }
}
