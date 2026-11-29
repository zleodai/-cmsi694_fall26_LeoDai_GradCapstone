using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Soaks;

namespace PlaytestOps.Web.Pages;

public sealed partial class SoaksModel
{
    public async Task<IActionResult> OnGetTimelineAsync(string id, int playerIndex, CancellationToken ct, int afterSequence = -1)
    {
        if (!ModelState.IsValid || playerIndex < 0 || afterSequence < -1) return BadRequest();
        var run = await db.SoakRuns.AsNoTracking().Where(r => r.Id == id)
            .Select(r => new { r.PlayerCount, r.State, r.ElapsedSeconds, r.ThresholdsJson, r.GraphicsEnabled }).SingleOrDefaultAsync(ct);
        if (run is null) return NotFound();
        if (playerIndex >= run.PlayerCount) return BadRequest();

        const int pageSize = 1000;
        var rows = await db.SoakSamples.AsNoTracking()
            .Where(s => s.RunId == id && s.PlayerIndex == playerIndex && s.Sequence > afterSequence)
            .OrderBy(s => s.Sequence)
            .Select(s => new { s.Sequence, s.ElapsedSeconds, s.Utc, s.PrivateBytes, s.WorkingSetBytes, s.CpuPercent,
                s.GpuPercent, s.GameRttMs, s.ActivityCycles, s.AcceptedInputs, s.AuthoritativeShots })
            .Take(pageSize + 1).ToListAsync(ct);
        const double bytesPerMiB = 1048576d;
        return new JsonResult(new {
            run.State, run.ElapsedSeconds, run.GraphicsEnabled, SoakThresholds.FromJson(run.ThresholdsJson).SampleSeconds,
            hasMore = rows.Count > pageSize,
            samples = rows.Take(pageSize).Select(s => new {
                s.Sequence, s.ElapsedSeconds, utc = AsUtc(s.Utc), privateMiB = s.PrivateBytes / bytesPerMiB,
                workingSetMiB = s.WorkingSetBytes / bytesPerMiB, s.CpuPercent, s.GpuPercent, s.GameRttMs,
                s.ActivityCycles, s.AcceptedInputs, s.AuthoritativeShots
            })
        });
    }

    public async Task<IActionResult> OnGetLogsAsync(string id, int playerIndex, double fromSeconds, double toSeconds,
        CancellationToken ct, string severity = "all", int offset = 0, int afterEvent = 0, int afterLog = 0,
        int? throughEvent = null, int? throughLog = null, bool? includeTail = null, bool entireRun = false)
    {
        if (!ModelState.IsValid || playerIndex < 0 || offset < 0 || !double.IsFinite(fromSeconds) ||
            !double.IsFinite(toSeconds) || fromSeconds < 0 || toSeconds < fromSeconds ||
            afterEvent < 0 || afterLog < 0 || throughEvent < afterEvent || throughLog < afterLog ||
            throughEvent.HasValue != throughLog.HasValue ||
            severity is not ("all" or "info" or "warning" or "error")) return BadRequest();
        var run = await db.SoakRuns.AsNoTracking().Where(r => r.Id == id)
            .Select(r => new { r.PlayerCount, r.CreatedUtc, r.StartedUtc, r.ElapsedSeconds,
                LastEvent = db.SoakEvents.Where(e => e.RunId == r.Id).Max(e => (int?)e.Sequence) ?? 0,
                LastLog = db.SoakPlayerLogs.Where(l => l.RunId == r.Id).Max(l => (int?)l.Sequence) ?? 0
            }).SingleOrDefaultAsync(ct);
        if (run is null) return NotFound();
        if (playerIndex >= run.PlayerCount) return BadRequest();
        if (entireRun)
        {
            fromSeconds = 0;
            toSeconds = run.ElapsedSeconds;
        }
        // Both maxima came from one SQLite statement. Freeze them across pages so a log
        // received later with an older player timestamp cannot shift an already-read page.
        var eventLimit = Math.Min(throughEvent ?? run.LastEvent, run.LastEvent);
        var logLimit = Math.Min(throughLog ?? run.LastLog, run.LastLog);
        var tail = entireRun || (includeTail ?? toSeconds >= run.ElapsedSeconds);
        var snapshot = new { throughEvent = eventLimit, throughLog = logLimit, includeTail = tail };
        if (fromSeconds > run.ElapsedSeconds) return new JsonResult(new { snapshot, entries = Array.Empty<object>(), hasMore = false });

        var origin = run.StartedUtc ?? run.CreatedUtc;
        var unity = db.SoakPlayerLogs.AsNoTracking().Where(l => l.RunId == id && l.PlayerIndex == playerIndex &&
            l.Sequence > afterLog && l.Sequence <= logLimit);
        // Keep startup and shutdown messages reachable at either end of the playback slider.
        if (fromSeconds > 0)
        {
            var fromUtc = origin.AddSeconds(fromSeconds);
            unity = unity.Where(l => l.Utc >= fromUtc);
        }
        if (!tail)
        {
            var toUtc = origin.AddSeconds(Math.Min(toSeconds, run.ElapsedSeconds));
            unity = unity.Where(l => l.Utc <= toUtc);
        }
        var logs = unity.Select(l => new { l.Utc, Source = 1, l.Sequence, PlayerIndex = (int?)l.PlayerIndex,
            Elapsed = (double?)null, Kind = "Player log", Severity = l.Level.ToLower(), l.Message, l.PlayerTimestamp });
        var events = db.SoakEvents.AsNoTracking().Where(e => e.RunId == id && e.Sequence > afterEvent && e.Sequence <= eventLimit &&
            (e.PlayerIndex == null || e.PlayerIndex == playerIndex) && e.ElapsedSeconds >= fromSeconds && e.ElapsedSeconds <= toSeconds)
            .Select(e => new { e.Utc, Source = 0, e.Sequence, e.PlayerIndex, Elapsed = (double?)e.ElapsedSeconds,
                e.Kind, Severity = e.Kind == "Unity error" || e.Kind == "Gameplay disconnect" ? "error" : "info",
                e.Message, PlayerTimestamp = false });
        var entries = events.Concat(logs);
        if (severity != "all") entries = entries.Where(e => e.Severity == severity);
        const int pageSize = 60;
        var page = await entries.OrderBy(e => e.Utc).ThenBy(e => e.Source).ThenBy(e => e.Sequence)
            .Skip(offset).Take(pageSize + 1).ToListAsync(ct);
        return new JsonResult(new {
            snapshot,
            entries = page.Take(pageSize).Select(e => new { e.Source, e.Sequence, utc = AsUtc(e.Utc).ToString("O"),
                elapsedSeconds = e.Elapsed ?? Math.Clamp((e.Utc - origin).TotalSeconds, 0, run.ElapsedSeconds),
                e.PlayerIndex, e.Kind, e.Severity, e.Message, timestampSource = e.PlayerTimestamp ? "player" : "dashboard" }),
            hasMore = page.Count > pageSize
        });
    }

    // SQLite returns UTC columns as an unspecified DateTime. Mark them before JSON serialization.
    private static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
