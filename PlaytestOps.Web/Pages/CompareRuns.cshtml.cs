using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.Sqlite;
using PlaytestOps.Web.Comparisons;
using PlaytestOps.Web.Streaming;

namespace PlaytestOps.Web.Pages;

[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(16384)]
public sealed class CompareRunsModel(SoakComparisonReader reader, ILogger<CompareRunsModel> logger) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? ProjectId { get; set; }
    [BindProperty(SupportsGet = true)] public string? BaselineId { get; set; }
    [BindProperty(SupportsGet = true)] public string? CandidateId { get; set; }
    public bool CanOperate => StreamingEndpoints.IsLocalRequest(HttpContext);
    public IReadOnlyList<ProjectOption> Projects { get; private set; } = [];
    public IReadOnlyList<SoakRunOption> Runs { get; private set; } = [];
    public IReadOnlyList<SoakRunOption> Candidates { get; private set; } = [];
    public ComparisonRunCard? Baseline { get; private set; }
    public ComparisonRunCard? Candidate { get; private set; }
    public string? SavedBaselineId { get; private set; }
    public string? Error { get; private set; }
    [TempData] public string? Notice { get; set; }
    public ComparisonResult? Comparison { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        try
        {
            Projects = await reader.ProjectsAsync(ct);
            if (ProjectId is null && (CandidateId ?? BaselineId) is { } linkedRun)
            {
                ProjectId = await reader.ProjectOfAsync(linkedRun, ct);
                if (ProjectId is null)
                {
                    Error = "The linked run is unavailable for comparison. Choose a finished soak with recorded measurements.";
                    return;
                }
            }
            ProjectId ??= Projects.FirstOrDefault()?.Id;
            if (ProjectId is null) return;
            Runs = await reader.RunsAsync(ProjectId, ct);
            if (Runs.Count == 0)
            {
                Error = "No finished soaks with recorded measurements are available for the requested project.";
                return;
            }
            var baseline = Runs.FirstOrDefault(r => r.Id == BaselineId);
            var candidate = Runs.FirstOrDefault(r => r.Id == CandidateId);
            if ((BaselineId is not null && baseline is null) || (CandidateId is not null && candidate is null))
            {
                Error = "One or both linked runs are unavailable for the selected project. Choose from the finished soaks with recorded measurements below.";
            }
            var scenario = (baseline ?? candidate ?? Runs[0]).Scenario;
            SavedBaselineId = await reader.SavedBaselineAsync(ProjectId, scenario, ct);
            if (BaselineId is null)
            {
                baseline = Runs.FirstOrDefault(r => r.Id == SavedBaselineId);
                BaselineId = baseline?.Id;
                // Opening the saved baseline from its timeline lets the operator choose its comparison partner.
                if (baseline is not null && baseline.Id == CandidateId) { CandidateId = null; candidate = null; }
            }
            Candidates = baseline is null ? Runs :
                Runs.Where(r => r.Id != baseline.Id && r.Scenario == baseline.Scenario).ToArray();
            if (baseline is not null) Baseline = await reader.CardAsync(baseline.Id, ct);
            if (candidate is not null) Candidate = await reader.CardAsync(candidate.Id, ct);
            if (Error is not null || Baseline is null || Candidate is null) return;
            if (BuildComparison.Incompatibility(Baseline.Profile, Candidate.Profile) is { } reason)
            {
                Error = reason;
                return;
            }
            var end = Math.Min(Baseline.ElapsedSeconds, Candidate.ElapsedSeconds);
            var before = await reader.SamplesAsync(Baseline.Id, end, ct);
            var after = await reader.SamplesAsync(Candidate.Id, end, ct);
            Comparison = BuildComparison.Compare(new ComparisonRun(Baseline.Profile, before), new ComparisonRun(Candidate.Profile, after));
        }
        catch (Exception ex) when (ex is SqliteException or JsonException)
        {
            logger.LogWarning(ex, "Could not read the saved comparison");
            Error = "The saved comparison could not be loaded. Check the dashboard log for details.";
        }
    }

    public async Task<IActionResult> OnPostSaveBaselineAsync(CancellationToken ct)
    {
        if (!StreamingEndpoints.BrowserRequest(HttpContext)) return StatusCode(403);
        if (ProjectId is null || BaselineId is null) return BadRequest("Select a project and a baseline run.");
        var runs = await reader.RunsAsync(ProjectId, ct, BaselineId, CandidateId);
        var baseline = runs.FirstOrDefault(r => r.Id == BaselineId);
        if (baseline is null) return BadRequest("Choose a finished, measured soak run from the selected project.");
        if (CandidateId is not null && !runs.Any(r => r.Id == CandidateId && r.Id != BaselineId && r.Scenario == baseline.Scenario))
            return BadRequest("Choose two different measured runs from the same project and scenario.");
        await reader.SaveBaselineAsync(baseline, ct);
        Notice = "Baseline saved for this project and scenario.";
        return RedirectToPage(new { ProjectId, BaselineId, CandidateId });
    }
}
