using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Soaks;
using PlaytestOps.Web.Streaming;

internal static class SoakPlayerLogChecks
{
    internal static async Task Verify(ApplicationDbContext db, Action<bool, string> check)
    {
        var run = new SoakRun { RequestKey = "log-check", PlayerCount = 2, State = "Finished" };
        db.SoakRuns.Add(run);
        var capture = new SoakPlayerLogCapture();
        var now = new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
        void Read(int index, params StreamingLog[] entries)
        {
            var participant = new SoakPlayerSnapshot("fixture", index, "fixture", null, null,
                false, null, null, null, null, Logs: entries);
            capture.Read(db, run, new SoakGroupSnapshot(run.Id, false, null, [participant]));
        }

        var first = new StreamingLog(1, now, "warning", "Loading area\nGame.Load()") { PlayerUtc = now.AddSeconds(-2) };
        Read(0, first);
        Read(0, first); // the supervisor returns its same snapshot until another message arrives
        Read(1, new StreamingLog(1, now, "Info", "connected"));
        Read(0, new StreamingLog(3, now, "exception", "Authorization: Bearer private-test"),
            new StreamingLog(4, now, "info", @"C:\Users\PrivateUser\build\area.cs"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var rows = await db.SoakPlayerLogs.Where(x => x.RunId == run.Id).OrderBy(x => x.Sequence).ToListAsync();
        check(rows.Count == 5 && rows[1].PlayerIndex == 1 && rows[2].Message.Contains("missed 1"),
            "Soak runtime logs deduplicate snapshots, retain separate player cursors, and identify missing entries.");
        check(rows[0].Utc == now.AddSeconds(-2).UtcDateTime && rows[0].PlayerTimestamp &&
              !rows[1].PlayerTimestamp && rows[1].Utc == now.UtcDateTime &&
              rows[0].Level == "Warning" && rows[0].Message.Contains("\nGame.Load()"),
            "Soak logs preserve source/receipt UTC, typed warning severity, and stack line breaks.");
        check(rows[3].Level == "Error" && !rows[3].Message.Contains("private-test") &&
              rows[4].Message.StartsWith("[user-home]"), "Report logs omit credential fields and workstation account paths.");

        for (var seq = 5; seq <= 410; seq++) Read(0, new StreamingLog(seq, now, "info", "repeated"));
        Read(0, new StreamingLog(411, now, "warning", "spike warning"),
            new StreamingLog(412, now.AddMinutes(1), "info", "capture resumed"));
        await db.SaveChangesAsync();
        var all = db.SoakPlayerLogs.AsNoTracking().Where(x => x.RunId == run.Id);
        check(await all.CountAsync(x => x.Message.Contains("capture limit reached")) == 1 &&
              await all.AnyAsync(x => x.Message == "spike warning") && await all.AnyAsync(x => x.Message == "capture resumed"),
            "An informational log flood is reported and preserves warnings and the next minute of detail.");
    }
}
