using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Bridge;
using PlaytestOps.Web.Formatting;
using PlaytestOps.Web.Loads;
using PlaytestOps.Web.Models;
using PlaytestOps.Web.Pipelines;
using PlaytestOps.Web.Services;
using PlaytestOps.Web.Soaks;
using PlaytestOps.Web.Workloads;
using Xunit;

namespace ReadinessVerification;

public sealed class OperatorTests : IDisposable
{
    private readonly SqliteConnection connection = new("Data Source=:memory:");
    private readonly ApplicationDbContext db;
    private static readonly PipelineBinding Binding = new("studio", "game", "repository", "project", "editor", ["main", "staging"]);
    private static WorkloadProfile Load => new("Nightly", [4, 8, 16, 32, 64], 43, false,
        new(20, 10, 4, 2, new LoadThresholds { MinimumServerTickRate = 51, MinimumAcceptancePercent = 98.5 }));
    private static WorkloadProfile Soak => new("Nightly", [3], 38, true, Soak: new(15,
        SoakThresholds.Default with { MemoryGrowthMiB = 32, MinimumInputsPerSecond = 12 }));

    public OperatorTests()
    {
        connection.Open();
        db = new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
    }

    [Fact]
    public void WindowsMonoAssemblyPathsAreCheckedBeforeStartingAPlayer()
    {
        const string relative = "Player_Data/Managed/System.Runtime.CompilerServices.Unsafe.dll";
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { artifacts = new[] { new { path = relative } } }));
        var directory = new string('x', 258 - relative.Length);
        Assert.Single(BuildManifestArtifacts.Read(doc.RootElement, directory));
        var ex = Assert.Throws<InvalidDataException>(() => BuildManifestArtifacts.Read(doc.RootElement, directory + "x").ToList());
        Assert.Contains("shorter folder", ex.Message);
    }

    [Fact]
    public async Task UpgradePreservesRunsAndAddsProfilesExactlyOnce()
    {
        await db.GetService<IMigrator>().MigrateAsync("20261129232413_AddBranchPipelines");
        db.UnityBuilds.Add(new UnityBuild { ProjectName = "Keep this build", State = "Succeeded" });
        await db.SaveChangesAsync();
        await db.Database.MigrateAsync();
        await db.Database.MigrateAsync();
        Assert.Empty(await db.WorkloadProfiles.ToListAsync());
        Assert.Equal("Keep this build", (await RunHistory.Query(db, true).SingleAsync()).Project);
    }

    [Fact]
    public async Task ProfileNamesAreTrimmedUniqueWithinKindAndReusableAcrossBuilds()
    {
        await db.Database.MigrateAsync();
        Assert.Null((await WorkloadProfiles.SaveAsync(db, "Load", Load with { Name = " Nightly " }, default)).Error);
        Assert.NotNull((await WorkloadProfiles.SaveAsync(db, "Load", Load with { Name = "NIGHTLY" }, default)).Error);
        Assert.Null((await WorkloadProfiles.SaveAsync(db, "Soak", Soak, default)).Error);
        var saved = await WorkloadProfiles.ListAsync(db, null, default);
        Assert.Equal(2, saved.Count);
        var load = saved.Single(s => s.Kind == "Load").Profile;
        Assert.Equal("Nightly", load.Name);
        var request = load.CreateLoad("request2", "new-build");
        Assert.Equal("new-build", request.BuildId);
        Assert.Equal(Load.Players, request.Targets);
        Assert.Equal(Load.Load!.Thresholds, request.Thresholds);
        var soak = saved.Single(s => s.Kind == "Soak").Profile.CreateSoak("request3", "other-build");
        Assert.Equal("other-build", soak.BuildId);
        Assert.Equal(Soak.Soak!.Thresholds, soak.Thresholds);
        Assert.True(soak.GraphicsEnabled);
    }

    [Fact]
    public async Task SavedRulesKeepTheirOwnSnapshotAfterDeletingAndReusingAProfileName()
    {
        await db.Database.MigrateAsync();
        await WorkloadProfiles.SaveAsync(db, "Load", Load, default);
        var profile = Assert.Single(await WorkloadProfiles.ListAsync(db, "Load", default)).Profile;
        PipelineStep[] steps = [new("Build"), new("Load", Players: profile.Players, Profile: profile)];
        db.Set<PipelineRuleRecord>().Add(new() { Plan = JsonSerializer.Serialize(steps) });
        await db.SaveChangesAsync();
        await db.WorkloadProfiles.ExecuteDeleteAsync();
        await WorkloadProfiles.SaveAsync(db, "Load", Load with { Seed = 100 }, default);
        db.ChangeTracker.Clear();
        var original = (await db.Set<PipelineRuleRecord>().SingleAsync()).ReadPlan()[1].Profile!;
        Assert.Equal(Load.Seed, original.Seed);
        Assert.Equal(Load.Load, original.Load);
        Assert.Equal(100, Assert.Single(await WorkloadProfiles.ListAsync(db, null, default)).Profile.Seed);
    }

    [Fact]
    public void AutomationRejectsMismatchedStepsAndAcceptsOldRulesWithoutProfiles()
    {
        static string? Validate(PipelineStep step) => PipelineSettings.Validate(
            new("Nightly", "studio", "main", false, [new("Build"), step]), Binding);
        Assert.Null(Validate(new("Soak", Minutes: 10)));
        Assert.Null(Validate(new("Load", Players: Load.Players, Profile: Load)));
        Assert.Null(Validate(new("Soak", Players: Soak.Players, Minutes: 15, Profile: Soak)));
        Assert.NotNull(Validate(new("Soak", Players: Soak.Players, Minutes: 5, Profile: Soak)));
        Assert.NotNull(Validate(new("Load", Players: [4], Profile: Load)));
        Assert.NotNull(Validate(new("Load", Players: Soak.Players, Profile: Soak)));
        Assert.NotNull(Validate(new("Build", Profile: Load)));
    }

    [Fact]
    public void ProfilesRejectUnusableGatesAndSchedules()
    {
        Assert.NotNull((Load with { Players = [4, 4] }).ValidationError("Load"));
        Assert.NotNull((Soak with { Players = [5] }).ValidationError("Soak"));
        Assert.NotNull((Load with { Soak = Soak.Soak }).ValidationError("Load"));
        Assert.NotNull((Soak with { Name = "bad\nname" }).ValidationError("Soak"));
        Assert.NotNull((Load with { Load = Load.Load! with { Thresholds = new() { MinimumInputsPerSecond = 0 } } }).ValidationError("Load"));
    }

    [Fact]
    public async Task HistoryCombinesFiveKindsAndRestrictsAutomationMetadataToLocalOperators()
    {
        await db.Database.MigrateAsync();
        var rule = new PipelineRuleRecord();
        var build = new UnityBuild { ProjectName = "Project_100%!", State = "Succeeded" };
        db.AddRange(rule, build, new PlaytestRun { Playtest = new() { Name = "Smoke" }, State = "Passed" },
            new LoadRun { State = "Finished", Verdict = "Failed", BuildId = build.Id },
            new SoakRun { State = "Running", PlayerCount = 3, DurationMinutes = 5, BuildId = "deleted", ProjectId = "Archived" },
            new PipelineRunRecord { RuleId = rule.Id, RuleName = "Preflight", Status = "Failed", Branch = "staging", Revision = 53 });
        await db.SaveChangesAsync();

        var all = RunHistory.Query(db, true);
        Assert.Equal(5, await all.CountAsync());
        Assert.Equal(4, await RunHistory.Query(db, false).CountAsync());
        Assert.False(await RunHistory.Query(db, false, "automation").AnyAsync());
        Assert.Equal(2, await all.WithStatus("failed").CountAsync());
        Assert.Equal(2, await all.WithStatus("passed").CountAsync());
        Assert.Equal("Archived", (await all.WithStatus("active").SingleAsync()).Project);
        Assert.Equal(2, await RunHistory.Query(db, true, search: "_100%!").CountAsync());
        Assert.Equal("automation", (await RunHistory.Query(db, true, search: "STAGING").SingleAsync()).Kind);
        Assert.Equal("test", (await RunHistory.Query(db, true, search: "smoke").SingleAsync()).Kind);
    }

    [Theory]
    [InlineData(3, 8, 23)]
    [InlineData(11, 1, 25)]
    public async Task PacificDayRespectsBothDaylightSavingTransitions(int month, int day, int hours)
    {
        await db.Database.MigrateAsync();
        var date = new DateOnly(2026, month, day);
        var start = PacificTime.DayStartUtc(date);
        var end = PacificTime.DayStartUtc(date.AddDays(1));
        Assert.Equal(hours, (end - start).TotalHours);
        foreach (var instant in new[] { start.AddSeconds(-1), start, end.AddSeconds(-1), end })
            db.UnityBuilds.Add(new() { RequestKey = Guid.NewGuid().ToString("N"), State = "Succeeded", RequestedAt = instant });
        await db.SaveChangesAsync();
        Assert.Equal(2, await RunHistory.Query(db, true, day: date).CountAsync());
    }
}
