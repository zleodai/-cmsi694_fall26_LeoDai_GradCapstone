using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Formatting;
using PlaytestOps.Web.Soaks;

namespace PlaytestOps.Web.Comparisons;

public sealed record ProjectOption(string Id, string Label);

public sealed record SoakRunOption(string Id, string ProjectId, string Scenario, string BuildId, DateTime CreatedUtc,
    int PlayerCount, int DurationMinutes, string Verdict)
{
    public string Label => $"{PacificTime.FormatUtc(CreatedUtc)} · build {ShortId(BuildId)} · {Scenario} · {PlayerCount} players · {DurationMinutes} min · {Verdict} · run {ShortId(Id)}";
    private static string ShortId(string id) => id[..Math.Min(8, id.Length)];
}

public sealed record ComparisonRunCard(ComparisonProfile Profile, string MachineSetup)
{
    public string Id => Profile.RunId;
    public string BuildId => Profile.BuildId;
    public string? BuildRevision => Profile.BuildRevision;
    public string? UnityVersion => Profile.UnityVersion;
    public string? BuildTarget => Profile.BuildTarget;
    public string? BuildProfile => Profile.BuildProfile;
    public string Scenario => Profile.Scenario;
    public int Seed => Profile.Seed!.Value;
    public int PlayerCount => Profile.PlayerCount;
    public int ConfiguredMinutes => (int)(Profile.ConfiguredSeconds / 60);
    public double ElapsedSeconds => Profile.ElapsedSeconds;
    public bool GraphicsEnabled => Profile.GraphicsEnabled!.Value;
    public double SampleSeconds => Profile.SampleSeconds;
    public string Verdict => Profile.Verdict;
}

public sealed class SoakComparisonReader(ApplicationDbContext db)
{
    private const string Workload = "Soak";

    private IQueryable<SoakRun> MeasuredRuns => db.SoakRuns.AsNoTracking().Where(r =>
        r.State == "Finished" && r.ElapsedSeconds > 0 && db.SoakSamples.Any(s => s.RunId == r.Id &&
            s.PlayerIndex >= 0 && s.PlayerIndex < r.PlayerCount && s.ElapsedSeconds >= 0 && s.ElapsedSeconds <= r.ElapsedSeconds &&
            (s.PrivateBytes >= 0 || s.WorkingSetBytes >= 0 || (s.CpuPercent >= 0 && s.CpuPercent <= 100) ||
             (r.GraphicsEnabled && s.GpuPercent >= 0 && s.GpuPercent <= 100) || s.Errors >= 0 || s.Disconnects >= 0 ||
             (s.PlayerIndex > 0 && s.GameRttMs >= 0 && s.GameRttMs <= double.MaxValue &&
              s.GameRttUtc >= s.Utc.AddSeconds(-3) && s.GameRttUtc <= s.Utc.AddSeconds(1)))));

    public Task<List<ProjectOption>> ProjectsAsync(CancellationToken ct) =>
        (from id in MeasuredRuns.Select(r => r.ProjectId).Distinct()
         join project in db.UnityProjects on id equals project.Id into projects
         from project in projects.DefaultIfEmpty()
         orderby project.Name, id
         select new ProjectOption(id, project.Name ?? id)).ToListAsync(ct);

    public Task<string?> ProjectOfAsync(string runId, CancellationToken ct) =>
        MeasuredRuns.Where(r => r.Id == runId).Select(r => r.ProjectId).SingleOrDefaultAsync(ct);

    public Task<List<SoakRunOption>> RunsAsync(string projectId, CancellationToken ct, string? baselineId = null, string? candidateId = null)
    {
        var runs = MeasuredRuns.Where(r => r.ProjectId == projectId);
        if (baselineId is not null) runs = runs.Where(r => r.Id == baselineId || r.Id == candidateId);
        return runs.OrderByDescending(r => r.CreatedUtc).ThenBy(r => r.Id)
            .Select(r => new SoakRunOption(r.Id, r.ProjectId, r.Scenario, r.BuildId, r.CreatedUtc, r.PlayerCount,
                r.DurationMinutes, r.Verdict)).ToListAsync(ct);
    }

    public Task<string?> SavedBaselineAsync(string projectId, string scenario, CancellationToken ct) =>
        db.ComparisonBaselines.AsNoTracking().Where(b => b.ProjectId == projectId && b.Workload == Workload &&
            b.Scenario == scenario).Select(b => b.RunId).SingleOrDefaultAsync(ct);

    public Task SaveBaselineAsync(SoakRunOption run, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ComparisonBaselines (ProjectId, Workload, Scenario, RunId, SavedUtc)
            VALUES ({run.ProjectId}, {Workload}, {run.Scenario}, {run.Id}, {DateTime.UtcNow})
            ON CONFLICT (ProjectId, Workload, Scenario) DO UPDATE SET RunId = excluded.RunId, SavedUtc = excluded.SavedUtc
            """, ct);

    public async Task<ComparisonRunCard?> CardAsync(string id, CancellationToken ct)
    {
        var row = await (from run in MeasuredRuns
            where run.Id == id
            join build in db.UnityBuilds on run.BuildId equals build.Id into builds
            from build in builds.DefaultIfEmpty()
            select new { run.Id, run.BuildId, run.ProjectId, run.State, run.Verdict, run.Scenario, run.Seed,
                run.PlayerCount, run.DurationMinutes, run.ElapsedSeconds, run.GraphicsEnabled, run.ThresholdsJson,
                run.MachineSetupJson, build.Revision, build.UnityVersion, build.ActiveTarget, build.ProfilePath,
                HasBuild = build != null }).SingleOrDefaultAsync(ct);
        if (row is null) return null;
        var limits = SoakThresholds.FromJson(row.ThresholdsJson);
        var machine = MachineSetup.FromJson(row.MachineSetupJson);
        var profile = new ComparisonProfile
        {
            RunId = row.Id, ProjectId = row.ProjectId, BuildId = row.BuildId, Workload = Workload,
            Scenario = row.Scenario, State = row.State, Verdict = row.Verdict, Seed = row.Seed,
            PlayerCount = row.PlayerCount, ConfiguredSeconds = row.DurationMinutes * 60.0, ElapsedSeconds = row.ElapsedSeconds,
            GraphicsEnabled = row.GraphicsEnabled, SampleSeconds = limits.SampleSeconds, WarmupSeconds = limits.WarmupSeconds,
            MinimumCoveragePercent = limits.MinimumCoveragePercent,
            // These three settings are compared and displayed individually.
            Thresholds = (limits with { SampleSeconds = 1, WarmupSeconds = 0, MinimumCoveragePercent = 100 }).ToJson(),
            BuildRevision = row.Revision, UnityVersion = row.UnityVersion, BuildTarget = row.ActiveTarget,
            BuildProfile = !row.HasBuild ? null : string.IsNullOrEmpty(row.ProfilePath) ? "Default build profile" :
                Path.IsPathRooted(row.ProfilePath) ? Path.GetFileName(row.ProfilePath) : row.ProfilePath,
            Hardware = machine
        };
        return new(profile, Describe(machine));
    }

    private static string Describe(MachineSetup? machine)
    {
        if (machine is null) return "Not recorded";
        var host = machine.MachineId is { Length: > 0 } id ? $"Machine {id[..Math.Min(id.Length, 8)]}" : "Machine ID unavailable";
        var ram = machine.PhysicalMemoryBytes is long bytes ? $"{bytes / 1073741824.0:0.#} GiB RAM" : "RAM unavailable";
        var os = string.IsNullOrWhiteSpace(machine.OperatingSystem) ? "OS unavailable" : machine.OperatingSystem;
        var cores = machine.LogicalProcessors > 0 ? $"{machine.LogicalProcessors} logical CPUs" : "CPU count unavailable";
        return string.Join(" · ", host, os, machine.CpuModel ?? "CPU model unavailable", cores, ram, machine.GpuModels ?? "GPU model unavailable");
    }

    public Task<List<ComparisonObservation>> SamplesAsync(string id, double endSeconds, CancellationToken ct) =>
        db.SoakSamples.AsNoTracking().Where(s => s.RunId == id && s.ElapsedSeconds >= 0 && s.ElapsedSeconds <= endSeconds)
            .OrderBy(s => s.PlayerIndex).ThenBy(s => s.ElapsedSeconds).ThenBy(s => s.Sequence)
            .Select(s => new ComparisonObservation { PlayerIndex = s.PlayerIndex, ElapsedSeconds = s.ElapsedSeconds,
                Utc = s.Utc, PrivateBytes = s.PrivateBytes, WorkingSetBytes = s.WorkingSetBytes, CpuPercent = s.CpuPercent,
                GpuPercent = s.GpuPercent, GameRttMs = s.GameRttMs, GameRttUtc = s.GameRttUtc,
                Errors = s.Errors, Disconnects = s.Disconnects }).ToListAsync(ct);
}
