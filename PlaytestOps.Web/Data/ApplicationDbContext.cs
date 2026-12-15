using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Comparisons;
using PlaytestOps.Web.Models;
using PlaytestOps.Web.Soaks;
using PlaytestOps.Web.Loads;
using PlaytestOps.Web.Workloads;

namespace PlaytestOps.Web.Data;

public class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : IdentityDbContext(options)
{
    public DbSet<Playtest> Playtests => Set<Playtest>();
    public DbSet<PlaytestRun> PlaytestRuns => Set<PlaytestRun>();
    public DbSet<UnityProject> UnityProjects => Set<UnityProject>();
    public DbSet<UnityBuild> UnityBuilds => Set<UnityBuild>();
    public DbSet<UnityBuildLog> UnityBuildLogs => Set<UnityBuildLog>();
    public DbSet<SoakRun> SoakRuns => Set<SoakRun>();
    public DbSet<ComparisonBaseline> ComparisonBaselines => Set<ComparisonBaseline>();
    public DbSet<SoakParticipant> SoakParticipants => Set<SoakParticipant>();
    public DbSet<SoakSample> SoakSamples => Set<SoakSample>();
    public DbSet<SoakEvent> SoakEvents => Set<SoakEvent>();
    public DbSet<SoakPlayerLog> SoakPlayerLogs => Set<SoakPlayerLog>();
    public DbSet<LoadRun> LoadRuns => Set<LoadRun>();
    public DbSet<LoadSample> LoadSamples => Set<LoadSample>();
    public DbSet<SavedWorkload> WorkloadProfiles => Set<SavedWorkload>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        Pipelines.PipelineSchema.Configure(builder);
        ConfigureBuilds(builder);
        ConfigureSoaks(builder);
        builder.Entity<SavedWorkload>(entity =>
        {
            entity.Property(p => p.Name).HasMaxLength(64).UseCollation("NOCASE");
            entity.HasIndex(p => new { p.Kind, p.Name }).IsUnique();
        });
        builder.Entity<LoadRun>(entity =>
        {
            entity.HasIndex(run => run.RequestKey).IsUnique();
            entity.HasIndex(run => run.CreatedUtc);
        });
        builder.Entity<LoadSample>(entity =>
        {
            entity.HasKey(sample => new { sample.RunId, sample.Sequence });
            entity.HasOne<LoadRun>().WithMany().HasForeignKey(sample => sample.RunId);
        });
        builder.Entity<PlaytestRun>(entity =>
        {
            entity.HasOne(run => run.Playtest).WithMany(test => test.Runs).HasForeignKey(run => run.PlaytestId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(run => new { run.PlaytestId, run.RequestedAt });
            entity.HasIndex(run => run.PlaytestId).IsUnique().HasFilter("State IN ('Queued', 'Pending', 'Running')");
            entity.HasIndex(run => new { run.State, run.RequestedAt, run.Id });
            entity.HasIndex(run => run.SessionId).IsUnique().HasFilter("State IN ('Pending', 'Running')");
            entity.ToTable("PlaytestRuns", table => table.HasCheckConstraint("CK_PlaytestRuns_State", "State IN ('Queued', 'Pending', 'Running', 'Passed', 'Failed')"));
        });
        builder.Entity<Playtest>(entity =>
        {
            entity.ToTable("Playtests", table =>
                table.HasCheckConstraint("CK_Playtests_Status", "Status IN (0, 1, 2, 3)"));
            entity.Property(test => test.Status).HasConversion<int>();
            entity.Property(test => test.IsAvailable).HasDefaultValue(true);
            entity.HasIndex(test => new { test.ProjectId, test.Mode, test.UniqueName }).IsUnique();
            entity.HasOne(test => test.Project).WithMany().HasForeignKey(test => test.ProjectId).OnDelete(DeleteBehavior.Restrict);
        });
    }
    internal static void ConfigureBuilds(ModelBuilder builder)
    {
        builder.Entity<UnityBuild>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => item.RequestKey).IsUnique();
            entity.HasIndex(item => new { item.ProjectId, item.RequestedAt });
            entity.HasIndex(item => item.ProjectId).IsUnique().HasFilter("State IN ('Pending', 'Running', 'Unknown')");
            entity.ToTable("UnityBuilds", table => table.HasCheckConstraint("CK_UnityBuilds_State", "State IN ('Pending', 'Running', 'Succeeded', 'Failed', 'Rejected', 'Unknown', 'Interrupted')"));
        });
        builder.Entity<UnityBuildLog>(entity =>
        {
            entity.HasKey(item => new { item.BuildId, item.Sequence });
            entity.HasOne<UnityBuild>().WithMany().HasForeignKey(item => item.BuildId).OnDelete(DeleteBehavior.Cascade);
            entity.ToTable("UnityBuildLogs");
        });
    }

    private static void ConfigureSoaks(ModelBuilder builder)
    {
        builder.Entity<SoakRun>(entity =>
        {
            entity.HasKey(run => run.Id);
            entity.HasIndex(run => run.RequestKey).IsUnique();
            entity.HasIndex(run => run.CreatedUtc);
            entity.HasIndex(run => run.AdmissionSlot).IsUnique()
                .HasFilter("State IN ('Starting','Running','Finalizing','CleaningUp')");
        });
        builder.Entity<ComparisonBaseline>(entity =>
        {
            entity.HasKey(baseline => new { baseline.ProjectId, baseline.Workload, baseline.Scenario });
            entity.HasOne<SoakRun>().WithMany()
                .HasPrincipalKey(run => new { run.Id, run.ProjectId, run.Scenario })
                .HasForeignKey(baseline => new { baseline.RunId, baseline.ProjectId, baseline.Scenario })
                .OnDelete(DeleteBehavior.Cascade);
            entity.ToTable("ComparisonBaselines", table =>
                table.HasCheckConstraint("CK_ComparisonBaselines_Workload", "Workload = 'Soak'"));
        });
        builder.Entity<SoakParticipant>(entity =>
        {
            entity.HasKey(player => new { player.RunId, player.PlayerIndex });
            entity.HasOne<SoakRun>().WithMany().HasForeignKey(player => player.RunId);
        });
        builder.Entity<SoakSample>(entity =>
        {
            entity.HasKey(sample => new { sample.RunId, sample.PlayerIndex, sample.Sequence });
            entity.HasOne<SoakParticipant>().WithMany()
                .HasForeignKey(sample => new { sample.RunId, sample.PlayerIndex });
        });
        builder.Entity<SoakEvent>(entity =>
        {
            entity.HasKey(entry => new { entry.RunId, entry.Sequence });
            entity.HasOne<SoakRun>().WithMany().HasForeignKey(entry => entry.RunId);
        });
        builder.Entity<SoakPlayerLog>(entity =>
        {
            entity.HasKey(entry => new { entry.RunId, entry.Sequence });
            entity.HasIndex(entry => new { entry.RunId, entry.Utc, entry.Sequence });
            entity.HasOne<SoakRun>().WithMany().HasForeignKey(entry => entry.RunId);
        });
    }
}
