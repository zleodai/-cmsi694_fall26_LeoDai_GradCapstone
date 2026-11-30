using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Loads;
using PlaytestOps.Web.Soaks;

namespace PlaytestOps.Web.Pipelines;

internal static class PipelineMultiplayerObservation
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    internal static async Task<PipelineActionResult> LoadAsync(IServiceScopeFactory scopes, string id, int[] targets,
        Func<string, CancellationToken, Task<bool>> cancelAndWait, CancellationToken ct)
    {
        var reportUrl = $"/Loads?id={id}";
        bool finished = false;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(5 + targets.Length * 4));
            while (true)
            {
                var run = await db.LoadRuns.AsNoTracking().SingleAsync(row => row.Id == id, deadline.Token);
                if (run.State == "Finished")
                {
                    finished = true;
                    if (run.Verdict != "Passed" || run.CleanupOutcome != "Released")
                        return new(false, $"Load verdict {run.Verdict}. Cleanup {run.CleanupOutcome}. {run.StopReason}", ReportUrl: reportUrl);
                    var report = JsonSerializer.Deserialize<LoadReport>(run.ReportJson);
                    var complete = report is not null && report.Stages.Select(stage => stage.Target).SequenceEqual(targets) &&
                        report.Stages.All(stage => stage.Verdict == "Passed" && stage.Errors == 0);
                    if (!complete || await LoadReportedErrorsAsync(db, id, deadline.Token))
                        return new(false, "Load did not confirm every stage passed with zero game errors.", ReportUrl: reportUrl);

                    return new(true, $"Load passed at {string.Join(" and ", targets)} players with zero game errors and confirmed cleanup.", ReportUrl: reportUrl);
                }
                if (run.State == "CleaningUp" && run.CleanupOutcome == "Pending")
                    return new(false, "Load player cleanup remains unconfirmed.", ReportUrl: reportUrl);
                await Task.Delay(PollInterval, deadline.Token);
            }
        }
        catch (Exception error)
        {
            return await ObservationFailureAsync("Load", id, reportUrl, error, finished, cancelAndWait);
        }
    }

    internal static async Task<PipelineActionResult> SoakAsync(IServiceScopeFactory scopes, string id, int minutes, int playerCount,
        Func<string, CancellationToken, Task<bool>> cancelAndWait, CancellationToken ct)
    {
        var reportUrl = $"/Soaks?id={id}";
        bool finished = false;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(minutes + 5));
            while (true)
            {
                var run = await db.SoakRuns.AsNoTracking().SingleAsync(row => row.Id == id, deadline.Token);
                if (run.State == "Finished")
                {
                    finished = true;
                    if (run.Verdict != "Passed" || run.CleanupOutcome != "Released")
                        return new(false, $"Soak verdict {run.Verdict}. Cleanup {run.CleanupOutcome}. {run.StopReason}", ReportUrl: reportUrl);
                    var report = JsonSerializer.Deserialize<SoakRunReport>(run.ReportJson);
                    var loggedErrors = await db.SoakPlayerLogs.AnyAsync(log => log.RunId == id &&
                        (log.Level == "Error" || log.Level == "Assert" || log.Level == "Exception"), deadline.Token);
                    if (run.ElapsedSeconds < minutes * 60 || report?.Players.Count != playerCount ||
                        report.Players.Any(player => player.Errors != 0) || loggedErrors)
                        return new(false, "Soak did not confirm the requested duration with zero game errors.", ReportUrl: reportUrl);

                    return new(true, $"Soak passed at {playerCount} players for {minutes} minutes with zero game errors and confirmed cleanup.", ReportUrl: reportUrl);
                }
                if (run.State == "CleaningUp" && run.CleanupOutcome == "Pending")
                    return new(false, "Soak player cleanup remains unconfirmed.", ReportUrl: reportUrl);
                await Task.Delay(PollInterval, deadline.Token);
            }
        }
        catch (Exception error)
        {
            return await ObservationFailureAsync("Soak", id, reportUrl, error, finished, cancelAndWait);
        }
    }

    private static async Task<bool> LoadReportedErrorsAsync(ApplicationDbContext db, string id, CancellationToken ct)
    {
        await foreach (var json in db.LoadSamples.AsNoTracking().Where(sample => sample.RunId == id)
            .Select(sample => sample.ObservationsJson).AsAsyncEnumerable().WithCancellation(ct))
        {
            var observation = JsonSerializer.Deserialize<LoadObservation>(json);
            if (observation is null || observation.Players.Any(player => player.Errors > 0 ||
                player.Logs.Any(log => log.Level.Equals("error", StringComparison.OrdinalIgnoreCase) ||
                    log.Level.Equals("assert", StringComparison.OrdinalIgnoreCase) ||
                    log.Level.Equals("exception", StringComparison.OrdinalIgnoreCase)))) return true;
        }
        return false;
    }

    private static async Task<PipelineActionResult> ObservationFailureAsync(string kind, string id,
        string reportUrl, Exception error, bool finished, Func<string, CancellationToken, Task<bool>> cancelAndWait)
    {
        var message = error is OperationCanceledException
            ? $"{kind} observation was cancelled or exceeded its deadline."
            : $"{kind} observation failed: {error.Message}";
        if (!finished)
        {
            // Observation may have lost its database connection. Wait for the owning worker's
            // cleanup directly, without querying the same broken context or cancelling a newer run.
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            try { await cancelAndWait(id, timeout.Token); }
            catch (Exception cleanupError)
            {
                message += $" Could not confirm player cleanup: {cleanupError.Message}";
            }
        }
        return new(false, message, ReportUrl: reportUrl);
    }
}
