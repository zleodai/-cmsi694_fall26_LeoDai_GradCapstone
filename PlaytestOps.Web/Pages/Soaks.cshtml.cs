using Microsoft.AspNetCore.Mvc;
using PlaytestOps.Web.Workloads;
using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Comparisons;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Models;
using PlaytestOps.Web.Soaks;
using PlaytestOps.Web.Streaming;
using System.Text.Json;

namespace PlaytestOps.Web.Pages;

[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(16384)]
public sealed partial class SoaksModel(ApplicationDbContext db, SoakCoordinator coordinator) : WorkloadPage("Soak")
{
    public IReadOnlyList<UnityBuild> Builds { get; private set; } = [];
    public IReadOnlyList<SoakRun> History { get; private set; } = [];
    public SoakDetails? Details { get; private set; }
    public bool CanCompare { get; private set; }
    public bool RequestedBuildUnavailable => CanOperate && !string.IsNullOrEmpty(BuildId) && Builds.All(build => build.Id != BuildId);
    public string? ConflictId { get; private set; }
    [BindProperty] public string RequestKey { get; set; } = Guid.NewGuid().ToString("N");
    [BindProperty] public int PlayerCount { get; set; } = 2;
    [BindProperty] public int DurationMinutes { get; set; } = 60;
    [BindProperty] public int Seed { get; set; } = 38;
    [BindProperty] public bool RenderGraphics { get; set; }
    [BindProperty] public double MemoryGrowthMiB { get; set; } = SoakThresholds.Default.MemoryGrowthMiB;
    [BindProperty] public double CpuPercent { get; set; } = SoakThresholds.Default.CpuPercent;
    [BindProperty] public double ClientP95RttMs { get; set; } = SoakThresholds.Default.ClientP95RttMs;
    [BindProperty] public double MinimumInputsPerSecond { get; set; } = SoakThresholds.Default.MinimumInputsPerSecond;

    public async Task<IActionResult> OnGetAsync(string? id, [FromServices] SoakComparisonReader comparisons, CancellationToken ct, string? buildId = null)
    {
        if (id is null)
        {
            BuildId = buildId ?? "";
            await LoadIndexAsync(ct);
        }
        else if ((Details = await GetDetailsAsync(id, ct)) is null) return NotFound();
        else if (Details.Run.State == "Finished") CanCompare = await comparisons.ProjectOfAsync(id, ct) is not null;
        return Page();
    }

    public async Task<IActionResult> OnGetProgressAsync(string id, CancellationToken ct)
    {
        var details = await GetDetailsAsync(id, ct);
        return details is null ? NotFound() : Partial("_SoakReport", details);
    }

    // Bounded response for unattended local verification.
    public async Task<IActionResult> OnGetSummaryAsync(string id, CancellationToken ct)
    {
        if (!StreamingEndpoints.BrowserRequest(HttpContext)) return StatusCode(403);
        var run = await db.SoakRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, ct);
        if (run is null) return NotFound();
        var report = ReadReport(run);
        var first = report?.Findings.FirstOrDefault(f => f.IsViolation) ?? report?.Findings.FirstOrDefault();
        return new JsonResult(new { run.Id, run.BuildId, run.Seed, run.State, run.Verdict, run.StopReason, run.CleanupOutcome,
            run.PlayerCount, run.DurationMinutes, run.ElapsedSeconds,
            players = report?.Players.Select(p => new { p.PlayerIndex, p.CoveragePercent, p.ActivityCycles, p.Errors, p.Disconnects }),
            firstFinding = first?.Message, findings = report?.Findings.Count, reportPath = Url.Page("/Soaks", new { id }) });
    }

    protected override WorkloadProfile ReadProfile(string name)
    {
        var limits = SoakThresholds.Default with
        {
            MemoryGrowthMiB = MemoryGrowthMiB, CpuPercent = CpuPercent,
            ClientP95RttMs = ClientP95RttMs, MinimumInputsPerSecond = MinimumInputsPerSecond
        };
        return new(name, [PlayerCount], Seed, RenderGraphics, Soak: new(DurationMinutes, limits));
    }

    protected override void ApplyProfile(WorkloadProfile profile)
    {
        var options = profile.Soak!;
        PlayerCount = profile.Players.Single();
        Seed = profile.Seed;
        RenderGraphics = profile.GraphicsEnabled;
        DurationMinutes = options.DurationMinutes;
        MemoryGrowthMiB = options.Thresholds.MemoryGrowthMiB;
        CpuPercent = options.Thresholds.CpuPercent;
        ClientP95RttMs = options.Thresholds.ClientP95RttMs;
        MinimumInputsPerSecond = options.Thresholds.MinimumInputsPerSecond;
    }

    public async Task<IActionResult> OnPostStartAsync(CancellationToken ct)
    {
        if (!StreamingEndpoints.BrowserRequest(HttpContext)) return StatusCode(403);
        if (ModelState.IsValid)
        {
            var result = await coordinator.RequestAsync(ReadProfile("Manual").CreateSoak(RequestKey, BuildId),
                $"{Request.Scheme}://{Request.Host}", ct);
            if (result.Error is null) return RedirectToPage(new { id = result.RunId });
            Error = result.Error;
            ConflictId = result.RunId;
            Response.StatusCode = result.Status;
        }
        else { Error = "Check the build, player count, duration, seed and numeric limits."; Response.StatusCode = 400; }
        await LoadIndexAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostCancelAsync(string id, CancellationToken ct)
    {
        if (!StreamingEndpoints.BrowserRequest(HttpContext)) return StatusCode(403);
        if (!await coordinator.CancelAsync(id, ct))
        {
            var state = await db.SoakRuns.AsNoTracking().Where(r => r.Id == id).Select(r => r.State).SingleOrDefaultAsync(ct);
            if (state is null) return NotFound();
            if (state is "Starting" or "Running")
                return StatusCode(409, "This soak is owned by another dashboard process. Open that dashboard to cancel it.");
        }
        return RedirectToPage(new { id });
    }

    protected override async Task LoadIndexAsync(CancellationToken ct)
    {
        if (CanOperate)
        {
            await LoadProfilesAsync(db, ct);
            var builds = await db.UnityBuilds.AsNoTracking()
                .Where(build => build.State == "Succeeded" && build.ActiveTarget == "StandaloneWindows64")
                .OrderByDescending(build => build.FinishedAt).ThenBy(build => build.Id).ToListAsync(ct);
            Builds = builds.Where(b => StreamingArtifactValidator.SupportsLaunchProfile(b, StreamingSupervisor.SoakProfile)).ToArray();
        }
        History = await db.SoakRuns.AsNoTracking().OrderByDescending(r => r.CreatedUtc).Take(50).ToListAsync(ct);
    }

    private static SoakRunReport? ReadReport(SoakRun run) => string.IsNullOrEmpty(run.ReportJson) ? null :
        JsonSerializer.Deserialize<SoakRunReport>(run.ReportJson);

    private async Task<SoakDetails?> GetDetailsAsync(string id, CancellationToken ct)
    {
        var run = await db.SoakRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, ct);
        if (run is null) return null;
        var players = await db.SoakParticipants.AsNoTracking().Where(p => p.RunId == id).OrderBy(p => p.PlayerIndex).ToListAsync(ct);
        var events = await db.SoakEvents.AsNoTracking().Where(e => e.RunId == id).OrderByDescending(e => e.Sequence).Take(100).ToArrayAsync(ct);
        // The summary needs one indexed lookup per player. The timeline reads its own pages of history.
        var samples = new List<SoakSample>(players.Count);
        foreach (var player in players)
        {
            var latest = await db.SoakSamples.AsNoTracking().Where(s => s.RunId == id && s.PlayerIndex == player.PlayerIndex)
                .OrderByDescending(s => s.Sequence).FirstOrDefaultAsync(ct);
            if (latest is not null) samples.Add(latest);
        }
        return new SoakDetails(run, players, events, samples, ReadReport(run), SoakThresholds.FromJson(run.ThresholdsJson), CanOperate);
    }
}

public sealed record SoakDetails(SoakRun Run, IReadOnlyList<SoakParticipant> Players, IReadOnlyList<SoakEvent> Events,
    IReadOnlyList<SoakSample> Samples, SoakRunReport? Report, SoakThresholds Limits, bool CanOperate);
