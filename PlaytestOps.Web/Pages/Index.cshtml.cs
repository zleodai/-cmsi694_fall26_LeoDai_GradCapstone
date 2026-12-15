using System.Data.Common;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Services;
using PlaytestOps.Web.Bridge;

namespace PlaytestOps.Web.Pages;

[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class IndexModel(IPlaytestService tests, BridgeRegistry registry, RunService runs,
    ApplicationDbContext database, ILogger<IndexModel> logger) : PageModel
{
    public TestListViewModel TestList { get; private set; } = new([]);

    public async Task OnGetAsync(CancellationToken cancellationToken) =>
        TestList = await LoadTestsAsync(cancellationToken);

    public async Task<IActionResult> OnGetTestsAsync(CancellationToken cancellationToken)
    {
        var model = await LoadTestsAsync(cancellationToken);
        Response.Headers["X-PlaytestOps-Fragment"] = "tests";
        return new PartialViewResult
        {
            ViewName = "_TestList",
            ViewData = new Microsoft.AspNetCore.Mvc.ViewFeatures.ViewDataDictionary<TestListViewModel>(ViewData, model),
            StatusCode = model.LoadFailed ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status200OK
        };
    }

    public async Task<IActionResult> OnPostRunAsync(int testId, CancellationToken cancellationToken)
    {
        // Account authentication is not present yet; execution is restricted to the local operator.
        if (!BridgeRegistry.IsLocalOperator(HttpContext)) return StatusCode(403);
        string notice;
        try
        {
            var requested = await runs.RequestAsync(testId, cancellationToken);
            notice = requested.Error ?? $"Added to queue — position {requested.QueuePosition}. Position 1 is next to run.";
        }
        catch (Exception ex) when (ex is DbException or Microsoft.EntityFrameworkCore.DbUpdateException)
        {
            logger.LogError(ex, "Could not request a test run.");
            notice = "Could not save the run request. Check the Editor before trying again.";
        }
        TestList = (await LoadTestsAsync(cancellationToken)) with { Notice = notice };
        if (Request.Headers["HX-Request"] == "true")
        {
            Response.Headers["X-PlaytestOps-Fragment"] = "tests";
            return new PartialViewResult { ViewName = "_TestList", ViewData = new Microsoft.AspNetCore.Mvc.ViewFeatures.ViewDataDictionary<TestListViewModel>(ViewData, TestList), StatusCode = TestList.LoadFailed ? 503 : 200 };
        }
        TempData["RunNotice"] = notice;
        return RedirectToPage();
    }

    private async Task<TestListViewModel> LoadTestsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var sessions = registry.List();
            var connectedProjects = sessions.Where(session => session.Connected).Select(session => session.ProjectId).ToHashSet();
            var pairedProjects = sessions.Select(session => session.ProjectId).ToHashSet();
            var active = await tests.HasActiveRunsAsync(pairedProjects, cancellationToken);
            // Keep disconnected project catalogs and individual logs out of the live test list.
            // The overview only needs counts, and never refreshes those during a domain reload.
            var summary = connectedProjects.Count == 0 && !active ? new SavedWorkSummary(
                await database.PlaytestRuns.CountAsync(cancellationToken),
                await database.PlaytestRuns.CountAsync(run => run.State == "Failed", cancellationToken),
                await database.UnityBuilds.CountAsync(cancellationToken),
                await database.LoadRuns.CountAsync(cancellationToken),
                await database.SoakRuns.CountAsync(cancellationToken),
                await database.UnityBuilds.AnyAsync(build => build.State == "Succeeded", cancellationToken)) : null;
            return new(await tests.GetTestsAsync(connectedProjects, cancellationToken),
                ConnectedProjects: connectedProjects, Notice: TempData["RunNotice"] as string,
                CanRun: BridgeRegistry.IsLocalOperator(HttpContext),
                HasActiveWork: active, SavedWork: summary);
        }
        catch (DbException exception)
        {
            logger.LogError(exception, "Could not load the playtest dashboard.");
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return new([], LoadFailed: true);
        }
    }
}
