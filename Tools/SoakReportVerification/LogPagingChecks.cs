using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Pages;
using PlaytestOps.Web.Soaks;

internal static class LogPagingChecks
{
    public static async Task VerifyAsync(ApplicationDbContext db, string runId, DateTime start, Action<bool, string> require)
    {
        var model = new SoaksModel(db, null!) { PageContext = new PageContext() };
        async Task<JsonElement> Read(int offset = 0, int afterEvent = 0, int afterLog = 0,
            int? throughEvent = null, int? throughLog = null)
        {
            var result = await model.OnGetLogsAsync(runId, 0, 0, 300, CancellationToken.None, offset: offset,
                afterEvent: afterEvent, afterLog: afterLog, throughEvent: throughEvent, throughLog: throughLog, entireRun: true);
            return JsonSerializer.SerializeToElement(((JsonResult)result).Value, JsonSerializerOptions.Web);
        }
        void Log(int sequence, DateTime utc) => db.SoakPlayerLogs.Add(new SoakPlayerLog
        {
            RunId = runId, PlayerIndex = 0, Sequence = sequence, Utc = utc, Level = "Info", Message = $"Log {sequence}"
        });
        static (int Source, int Sequence)[] Keys(JsonElement page) => page.GetProperty("entries").EnumerateArray()
            .Select(row => (row.GetProperty("source").GetInt32(), row.GetProperty("sequence").GetInt32())).ToArray();

        for (int i = 1; i <= 61; i++) Log(i, start.AddSeconds(i));
        await db.SaveChangesAsync();
        var firstPage = await Read();
        var snapshot = firstPage.GetProperty("snapshot");
        var lastEvent = snapshot.GetProperty("throughEvent").GetInt32();
        var lastLog = snapshot.GetProperty("throughLog").GetInt32();
        require(firstPage.GetProperty("hasMore").GetBoolean() && Keys(firstPage).Length == 60,
            "A mixed player and group log stream should have a second page.");

        // The player delivered a message after the first read with an original timestamp
        // among the rows on that first page. The new event shares its exact timestamp.
        var delayedUtc = start.AddSeconds(2).AddTicks(9);
        Log(62, delayedUtc);
        db.SoakEvents.Add(new SoakEvent { RunId = runId, Sequence = 2, Utc = delayedUtc, ElapsedSeconds = 2, Kind = "Fixture" });
        await db.SaveChangesAsync();
        var history = await Read(offset: 60, throughEvent: lastEvent, throughLog: lastLog);
        var original = Keys(firstPage).Concat(Keys(history)).ToArray();
        require(!history.GetProperty("hasMore").GetBoolean() && original.Length == 62 && original.Distinct().Count() == 62 &&
                !original.Contains((1, 62)) && !original.Contains((0, 2)),
            "Reading page two after a backdated arrival must retain every original row exactly once.");
        var newRows = await Read(afterEvent: lastEvent, afterLog: lastLog);
        require(Keys(newRows).SequenceEqual([(0, 2), (1, 62)]) &&
                newRows.GetProperty("entries")[0].GetProperty("utc").GetString() == delayedUtc.ToString("O"),
            "Incremental reads must deliver delayed timestamps with exact UTC precision and stable group/player ordering.");
    }
}
