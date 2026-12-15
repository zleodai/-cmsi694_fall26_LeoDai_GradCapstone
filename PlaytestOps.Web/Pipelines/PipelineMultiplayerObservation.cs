using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Loads;
using PlaytestOps.Web.Soaks;

namespace PlaytestOps.Web.Pipelines;

internal static class PipelineMultiplayerObservation
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    internal static async Task<PipelineActionResult> LoadAsync(IServiceScopeFactory scopes, string id, LoadRequest request,
        Func<string, CancellationToken, Task<bool>> cancelAndWait, CancellationToken ct, TimeSpan? timeout = null)
    {
        var reportUrl = $"/Loads?id={id}";
        var targets = request.Targets;
        bool finished = false;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout ?? TimeSpan.FromMinutes(5 + targets.Length * 4));
            while (true)
            {
                var run = await db.LoadRuns.AsNoTracking().SingleAsync(row => row.Id == id, deadline.Token);
                if (run.State == "Finished")
                {
                    finished = true;
                    if (run.Verdict != "Passed" || run.CleanupOutcome != "Released")
                        return new(false, $"Load verdict {run.Verdict}. Cleanup {run.CleanupOutcome}. {run.StopReason}", ReportUrl: reportUrl);
                    if (!await HasCleanLoadSamplesAsync(db, run, request, deadline.Token))
                        return new(false, "Load needs current measurements for every player at every requested stage and zero game errors.", ReportUrl: reportUrl);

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

    internal static async Task<PipelineActionResult> SoakAsync(IServiceScopeFactory scopes, string id, SoakRequest request,
        Func<string, CancellationToken, Task<bool>> cancelAndWait, CancellationToken ct)
    {
        var reportUrl = $"/Soaks?id={id}";
        var minutes = request.DurationMinutes;
        var playerCount = request.PlayerCount;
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
                    if (!await HasCleanSoakSamplesAsync(db, run, request, deadline.Token))
                        return new(false, "Soak needs current performance evidence for every player, the full duration and zero game errors.", ReportUrl: reportUrl);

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

    private static async Task<bool> HasCleanLoadSamplesAsync(ApplicationDbContext db, LoadRun run, LoadRequest request, CancellationToken ct)
    {
        var config = request.ToConfiguration();
        var report = JsonSerializer.Deserialize<LoadReport>(run.ReportJson);
        if (run.BuildId != request.BuildId || run.RequestKey != request.RequestKey ||
            config.ValidationError() != null || run.ConfigurationJson != JsonSerializer.Serialize(config) ||
            report?.Stages is not { Length: > 0 } stages ||
            !stages.Select(s => s.Target).SequenceEqual(config.Targets) ||
            stages.Any(s => s.Verdict != "Passed" || s.Errors != 0 || !s.HasPerformanceEvidence() ||
                s.MeasurementStartedUtc == null || s.MeasuredSeconds < config.HoldSeconds)) return false;

        // Each sample uses the run stopwatch. The final reading and measured duration share
        // that clock, so their difference recovers the exact stage origin without rounding
        // a late capture into a different one-second bucket. Stream the large JSON rows once.
        var rows = db.LoadSamples.AsNoTracking().Where(sample => sample.RunId == run.Id);
        var ends = await rows.Where(s => s.Phase == "Measuring").GroupBy(s => s.Target)
            .Select(g => new { Target = g.Key, End = g.Max(s => s.ElapsedSeconds) })
            .ToDictionaryAsync(s => s.Target, s => s.End, ct);
        if (ends.Count != stages.Length || stages.Any(s => !ends.ContainsKey(s.Target))) return false;
        var planned = LoadMeasurement.EmptyReport(config).Stages;
        var index = 0;
        var measurement = new LoadStageMeasurement(planned[index], config);
        double previous = -1;
        bool Passed()
        {
            var result = measurement.Evaluate(stages[index].MeasuredSeconds, complete: true);
            return result.Verdict == "Passed" && result.Errors == 0 && result.HasPerformanceEvidence();
        }

        await foreach (var sample in rows.OrderBy(s => s.Sequence).AsAsyncEnumerable().WithCancellation(ct))
        {
            var observation = JsonSerializer.Deserialize<LoadObservation>(sample.ObservationsJson);
            if (observation is null || observation.Players.Any(player => player.Errors > 0 || player.DroppedEvents > 0 ||
                player.Logs.Any(log => log.Level.Equals("error", StringComparison.OrdinalIgnoreCase) ||
                    log.Level.Equals("assert", StringComparison.OrdinalIgnoreCase) ||
                    log.Level.Equals("exception", StringComparison.OrdinalIgnoreCase)))) return false;
            if (sample.Target != stages[index].Target)
            {
                if (!Passed() || ++index >= stages.Length || sample.Target != stages[index].Target) return false;
                measurement = new LoadStageMeasurement(planned[index], config, measurement.CumulativeErrors);
            }
            if (sample.Phase is "Joining" or "Settling") continue;
            if (sample.Phase != "Measuring" || !double.IsFinite(sample.ElapsedSeconds) || sample.ElapsedSeconds <= previous)
                return false;
            previous = sample.ElapsedSeconds;
            var stage = stages[index];
            var elapsed = sample.ElapsedSeconds - (ends[sample.Target] - stage.MeasuredSeconds);
            var wallTime = (sample.Utc - stage.MeasurementStartedUtc!.Value).TotalSeconds;
            if (elapsed < 0 || Math.Abs(wallTime - elapsed) > 0.5 ||
                observation.Players.Any(p => p.Ready && (p.TelemetryUtc is not { } stamp ||
                    (sample.Utc - stamp.UtcDateTime).TotalSeconds is < -1 or > 5) ||
                    p.GameRttMs.HasValue && (p.GameRttUtc is not { } pong ||
                    (sample.Utc - pong.UtcDateTime).TotalSeconds is < -1 or > 3))) return false;
            measurement.Add(observation, elapsed);
        }
        return index == stages.Length - 1 && Passed();
    }

    private static async Task<bool> HasCleanSoakSamplesAsync(ApplicationDbContext db, SoakRun run, SoakRequest request, CancellationToken ct)
    {
        var report = JsonSerializer.Deserialize<SoakRunReport>(run.ReportJson);
        if (run.BuildId != request.BuildId || run.RequestKey != request.RequestKey ||
            run.Seed != request.Seed || run.GraphicsEnabled != request.GraphicsEnabled ||
            run.PlayerCount != request.PlayerCount || run.DurationMinutes != request.DurationMinutes ||
            run.ElapsedSeconds < run.DurationMinutes * 60 || request.Thresholds.ValidationError() != null ||
            run.ThresholdsJson != request.Thresholds.ToJson() || report?.Verdict != "Passed" ||
            !report.HasPerformanceEvidence() || report.Players.Count != run.PlayerCount ||
            report.Players.Any(p => p.Errors != 0 || p.Disconnects != 0)) return false;
        if (await db.SoakPlayerLogs.AnyAsync(log => log.RunId == run.Id &&
            (log.Level == "Error" || log.Level == "Assert" || log.Level == "Exception"), ct)) return false;

        // At most one reading per scheduled interval plus the final endpoint. Rebuild once
        // after cleanup, never during polling. A count cannot prove what those readings say.
        var maximum = run.PlayerCount * (1 + (int)Math.Ceiling(run.DurationMinutes * 60d / request.Thresholds.SampleSeconds));
        var samples = await db.SoakSamples.AsNoTracking().Where(s => s.RunId == run.Id)
            .Take(maximum + 1).ToListAsync(ct);
        if (samples.Count > maximum || samples.Count != report.Players.Sum(p => p.SampleCount)) return false;
        var replay = SoakReport.Build(run, samples);
        return replay.Verdict == "Passed" && replay.HasPerformanceEvidence() && replay.Players.SequenceEqual(report.Players);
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
