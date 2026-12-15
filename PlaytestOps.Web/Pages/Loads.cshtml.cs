using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using PlaytestOps.Web.Workloads;
using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Loads;
using PlaytestOps.Web.Streaming;

namespace PlaytestOps.Web.Pages;

[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(16384)]
public sealed class LoadsModel(ApplicationDbContext db, LoadCoordinator coordinator) : WorkloadPage("Load")
{
    private static readonly LoadThresholds DefaultThresholds = new();

    public IReadOnlyList<LoadBuildOption> Builds { get; private set; } = [];
    public IReadOnlyList<LoadHistoryEntry> History { get; private set; } = [];
    public LoadDetails? Details { get; private set; }
    public bool RequestedBuildUnavailable => CanOperate && !string.IsNullOrEmpty(BuildId) && Builds.All(build => build.Id != BuildId);
    public string? ConflictId { get; private set; }

    [BindProperty] public string RequestKey { get; set; } = Guid.NewGuid().ToString("N");
    [BindProperty] public string Targets { get; set; } = "4, 8, 16, 32";
    [BindProperty] public int HoldSeconds { get; set; } = 300;
    [BindProperty] public int SettleSeconds { get; set; } = 60;
    [BindProperty] public int JoinBatchSize { get; set; } = 4;
    [BindProperty] public int JoinIntervalSeconds { get; set; } = 2;
    [BindProperty] public int Seed { get; set; } = 39;
    [BindProperty] public bool GraphicsEnabled { get; set; }
    [BindProperty] public double CpuPercent { get; set; } = DefaultThresholds.CpuPercent;
    [BindProperty] public double ServerPrivateMiB { get; set; } = DefaultThresholds.ServerPrivateMiB;
    [BindProperty] public double ClientP95RttMs { get; set; } = DefaultThresholds.ClientP95RttMs;
    [BindProperty] public int AllowedErrors { get; set; } = DefaultThresholds.AllowedErrors;
    [BindProperty] public int MinimumInputs { get; set; } = DefaultThresholds.MinimumInputs;
    [BindProperty] public int MinimumShots { get; set; } = DefaultThresholds.MinimumShots;
    [BindProperty] public double MinimumInputsPerSecond { get; set; } = DefaultThresholds.MinimumInputsPerSecond;
    [BindProperty] public double MinimumAcceptancePercent { get; set; } = DefaultThresholds.MinimumAcceptancePercent;
    [BindProperty] public int MinimumServerTickRate { get; set; } = DefaultThresholds.MinimumServerTickRate;

    public async Task<IActionResult> OnGetAsync(string? id, CancellationToken ct, string? buildId = null)
    {
        if (id is null)
        {
            BuildId = buildId ?? "";
            await LoadIndexAsync(ct);
        }
        else if ((Details = await GetDetailsAsync(id, ct)) is null) return NotFound();
        return Page();
    }

    public async Task<IActionResult> OnGetProgressAsync(string id, CancellationToken ct)
    {
        var details = await GetDetailsAsync(id, ct);
        return details is null ? NotFound() : Partial("_LoadReport", details);
    }

    public async Task<IActionResult> OnGetSummaryAsync(string id, CancellationToken ct)
    {
        if (!StreamingEndpoints.BrowserRequest(HttpContext)) return StatusCode(403);
        var details = await GetDetailsAsync(id, ct);
        if (details is null) return NotFound();
        var run = details.Run;
        var report = details.Report;
        return new JsonResult(new
        {
            run.Id, run.BuildId, run.State, run.Verdict, run.StopReason, run.LimitSource, run.CleanupOutcome,
            run.StartedUtc, run.FinishedUtc, details.Configuration,
            highestConnected = report?.HighestConnected,
            highestSustained = report?.HighestSustained,
            highestPassing = report?.HighestPassing,
            firstFailedTarget = report?.FirstFailedTarget,
            stages = report?.Stages,
            participants = report?.Participants,
            reportPath = Url.Page("/Loads", new { id })
        });
    }

    public async Task<IActionResult> OnGetDiagnosticsAsync(string id, CancellationToken ct)
    {
        if (!CanOperate) return StatusCode(403);
        if (!Guid.TryParseExact(id, "N", out _)) return NotFound();
        var state = await db.LoadRuns.AsNoTracking().Where(run => run.Id == id).Select(run => run.State).SingleOrDefaultAsync(ct);
        if (state is null) return NotFound();
        if (state != "Finished") return StatusCode(409, "Wait until the run has finished to download its diagnostics.");

        Response.ContentType = "application/x-ndjson";
        Response.Headers.ContentDisposition = $"attachment; filename=load-{id}-diagnostics.ndjson";
        await using var output = new StreamWriter(Response.Body, new UTF8Encoding(false), leaveOpen: true);
        var samples = db.LoadSamples.AsNoTracking().Where(sample => sample.RunId == id).OrderBy(sample => sample.Sequence);
        await foreach (var sample in samples.AsAsyncEnumerable().WithCancellation(ct))
        {
            using var observations = JsonDocument.Parse(sample.ObservationsJson);
            var line = JsonSerializer.Serialize(new { sample.RunId, sample.Sequence, sample.Target, sample.Phase, sample.Utc,
                sample.ElapsedSeconds, observations = observations.RootElement });
            await output.WriteLineAsync(line.AsMemory(), ct);
        }
        await output.FlushAsync(ct);
        return new EmptyResult();
    }

    protected override WorkloadProfile? ReadProfile(string name)
    {
        if (!TryParseTargets(Targets, out var targets)) return null;
        var limits = new LoadThresholds
        {
            CpuPercent = CpuPercent,
            ServerPrivateMiB = ServerPrivateMiB,
            ClientP95RttMs = ClientP95RttMs,
            AllowedErrors = AllowedErrors,
            MinimumInputs = MinimumInputs,
            MinimumShots = MinimumShots,
            MinimumInputsPerSecond = MinimumInputsPerSecond,
            MinimumAcceptancePercent = MinimumAcceptancePercent,
            MinimumServerTickRate = MinimumServerTickRate
        };
        return new(name, targets, Seed, GraphicsEnabled,
            Load: new(HoldSeconds, SettleSeconds, JoinBatchSize, JoinIntervalSeconds, limits));
    }

    protected override void ApplyProfile(WorkloadProfile profile)
    {
        var options = profile.Load!;
        Targets = string.Join(", ", profile.Players);
        Seed = profile.Seed;
        GraphicsEnabled = profile.GraphicsEnabled;
        HoldSeconds = options.HoldSeconds;
        SettleSeconds = options.SettleSeconds;
        JoinBatchSize = options.JoinBatchSize;
        JoinIntervalSeconds = options.JoinIntervalSeconds;
        CpuPercent = options.Thresholds.CpuPercent;
        ServerPrivateMiB = options.Thresholds.ServerPrivateMiB;
        ClientP95RttMs = options.Thresholds.ClientP95RttMs;
        AllowedErrors = options.Thresholds.AllowedErrors;
        MinimumInputs = options.Thresholds.MinimumInputs;
        MinimumShots = options.Thresholds.MinimumShots;
        MinimumInputsPerSecond = options.Thresholds.MinimumInputsPerSecond;
        MinimumAcceptancePercent = options.Thresholds.MinimumAcceptancePercent;
        MinimumServerTickRate = options.Thresholds.MinimumServerTickRate;
    }

    public async Task<IActionResult> OnPostStartAsync(CancellationToken ct)
    {
        if (!StreamingEndpoints.BrowserRequest(HttpContext)) return StatusCode(403);
        if (!ModelState.IsValid || ReadProfile("Manual") is not { } profile)
        {
            Error = "Enter increasing whole-number player totals separated by commas and check the numeric fields.";
            Response.StatusCode = 400;
        }
        else
        {
            var request = profile.CreateLoad(RequestKey, BuildId);
            var result = await coordinator.RequestAsync(request, $"{Request.Scheme}://{Request.Host}", ct);
            if (result.Error is null) return RedirectToPage(new { id = result.RunId });
            Error = result.Error;
            ConflictId = result.RunId;
            Response.StatusCode = result.Status;
        }

        await LoadIndexAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostCancelAsync(string id, CancellationToken ct)
    {
        if (!StreamingEndpoints.BrowserRequest(HttpContext)) return StatusCode(403);
        if (!await coordinator.CancelAsync(id, ct))
        {
            var state = await db.LoadRuns.AsNoTracking().Where(run => run.Id == id).Select(run => run.State).SingleOrDefaultAsync(ct);
            if (state is null) return NotFound();
            if (state is "Starting" or "Running")
                return StatusCode(409, "Open the dashboard that started this load test to cancel it.");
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
            Builds = builds.Select(build => new LoadBuildOption(build.Id, build.ProjectName, build.RequestedAt,
                    StreamingArtifactValidator.LoadPlayerLimit(build) ?? 0))
                .Where(build => build.PlayerLimit > 0).ToArray();
        }

        var runs = await db.LoadRuns.AsNoTracking().OrderByDescending(run => run.CreatedUtc).Take(50)
            .Select(run => new { run.Id, run.CreatedUtc, run.State, run.Verdict, run.ConfigurationJson }).ToListAsync(ct);
        History = runs.Select(run => new LoadHistoryEntry(run.Id, run.CreatedUtc, run.State, run.Verdict,
            ReadConfiguration(run.ConfigurationJson).Targets)).ToArray();
    }

    private async Task<LoadDetails?> GetDetailsAsync(string id, CancellationToken ct)
    {
        var run = await db.LoadRuns.AsNoTracking().SingleOrDefaultAsync(run => run.Id == id, ct);
        if (run is null) return null;
        var report = string.IsNullOrEmpty(run.ReportJson) ? null : JsonSerializer.Deserialize<LoadReport>(run.ReportJson);
        return new LoadDetails(run, ReadConfiguration(run.ConfigurationJson), report, CanOperate);
    }

    private static LoadConfiguration ReadConfiguration(string json) =>
        JsonSerializer.Deserialize<LoadConfiguration>(json) ?? throw new JsonException("Missing load configuration.");

    private static bool TryParseTargets(string? value, out int[] targets)
    {
        targets = [];
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1024) return false;

        var parts = value.Split(',', StringSplitOptions.TrimEntries);
        var parsed = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out parsed[i])) return false;
            if (parsed[i] < 2 || i > 0 && parsed[i] <= parsed[i - 1]) return false;
        }

        targets = parsed;
        return true;
    }
}

public sealed record LoadBuildOption(string Id, string ProjectName, DateTime RequestedAt, int PlayerLimit);
public sealed record LoadHistoryEntry(string Id, DateTime CreatedUtc, string State, string Verdict, int[] Targets);
public sealed record LoadDetails(LoadRun Run, LoadConfiguration Configuration, LoadReport? Report, bool CanOperate);
