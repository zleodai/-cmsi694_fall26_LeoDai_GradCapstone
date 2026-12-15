using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Loads;
using PlaytestOps.Web.Soaks;
using System.Text.Json;

// Explicitly invoked offline replay for archived results. The regular test command does not
// depend on a particular project, machine, or recorded session.
internal static class Replay
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task Run(string[] args)
    {
        if (args is ["--load", var summary, var diagnostics])
            ReadLoad(summary, diagnostics);
        else if (args is ["--soak", var copy, var id])
            await ReadSoak(copy, id);
        else throw new ArgumentException("Specify --load summary.json diagnostics.ndjson or --soak archive.db runId");
    }

    private static void ReadLoad(string summary, string diagnostics)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(summary));
        var run = doc.RootElement;
        var config = run.GetProperty("configuration").Deserialize<LoadConfiguration>(Json)!;
        if (config.ValidationError() is { } error) throw new InvalidDataException(error);
        var archived = run.GetProperty("stages").Deserialize<LoadStageResult[]>(Json)!;
        var planned = LoadMeasurement.EmptyReport(config).Stages;
        var stages = new Dictionary<int, LoadStageMeasurement>();
        LoadStageMeasurement? previous = null;
        var seconds = new Dictionary<int, double>();
        foreach (var line in File.ReadLines(diagnostics))
        {
            using var sample = JsonDocument.Parse(line);
            var row = sample.RootElement;
            if (row.GetProperty("RunId").GetString() != run.GetProperty("id").GetString())
                throw new InvalidDataException("The diagnostics belong to another run.");
            if (row.GetProperty("Phase").GetString() != "Measuring") continue;
            int target = row.GetProperty("Target").GetInt32();
            if (!stages.TryGetValue(target, out var measurement))
            {
                if (stages.Count >= planned.Length || planned[stages.Count].Target != target)
                    throw new InvalidDataException("Recorded load stages are out of order.");
                measurement = new LoadStageMeasurement(planned[stages.Count], config, previous?.CumulativeErrors);
                stages.Add(target, measurement);
                previous = measurement;
            }
            else if (measurement != previous) throw new InvalidDataException("Recorded stages overlap.");
            var stage = archived.Single(s => s.Target == target);
            var start = stage.MeasurementStartedUtc ?? throw new InvalidDataException("Missing stage timestamp.");
            seconds[target] = (row.GetProperty("Utc").GetDateTime() - start).TotalSeconds;
            measurement.Add(row.GetProperty("observations").Deserialize<LoadObservation>(Json)!, seconds[target]);
        }
        var results = planned.Select(stage => stages.TryGetValue(stage.Target, out var measured)
            ? measured.Evaluate(seconds[stage.Target], true) : stage).ToArray();
        Console.WriteLine(JsonSerializer.Serialize(new { source = "Archived load replay", config, stages = results }, Json));
    }

    private static async Task ReadSoak(string copy, string id)
    {
        var connection = new SqliteConnectionStringBuilder { DataSource = Path.GetFullPath(copy), Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection.ToString()).Options);
        // Project only the original measurement fields. Older archives predate GPU sampling and machine metadata.
        var run = await db.SoakRuns.AsNoTracking().Where(r => r.Id == id).Select(r => new SoakRun
        {
            Id = r.Id, PlayerCount = r.PlayerCount, DurationMinutes = r.DurationMinutes,
            ElapsedSeconds = r.ElapsedSeconds, ThresholdsJson = r.ThresholdsJson
        }).SingleAsync();
        var samples = await db.SoakSamples.AsNoTracking().Where(s => s.RunId == id).Select(s => new SoakSample
        {
            RunId = s.RunId, PlayerIndex = s.PlayerIndex, Sequence = s.Sequence, Utc = s.Utc, ElapsedSeconds = s.ElapsedSeconds,
            PrivateBytes = s.PrivateBytes, CpuPercent = s.CpuPercent, GameRttMs = s.GameRttMs, GameRttUtc = s.GameRttUtc,
            ActivityCycles = s.ActivityCycles, AcceptedInputs = s.AcceptedInputs, AuthoritativeShots = s.AuthoritativeShots,
            Errors = s.Errors, Disconnects = s.Disconnects, DroppedEvents = s.DroppedEvents
        }).ToListAsync();
        var report = SoakReport.Build(run, samples);
        Console.WriteLine(JsonSerializer.Serialize(new { source = "Archived soak replay", run.Id, report }, Json));
    }
}
