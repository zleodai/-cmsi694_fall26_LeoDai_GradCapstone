using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Models;
using PlaytestOps.Web.Soaks;

var start = new DateTime(2026, 11, 19, 0, 0, 0, DateTimeKind.Utc);
var run = new SoakRun { PlayerCount = 2, DurationMinutes = 5, ElapsedSeconds = 300, RequestKey = "first",
    ThresholdsJson = (SoakThresholds.Default with { SampleSeconds = 5 }).ToJson() };
var checks = 0;
void Require(bool result, string message)
{
    if (!result) throw new InvalidOperationException(message);
    checks++;
}
SoakSample[] Samples()
{
    return Enumerable.Range(0, 61).SelectMany(tick => Enumerable.Range(0, 2).Select(index =>
        new SoakSample
        {
            RunId = run.Id, Sequence = tick, PlayerIndex = index, Utc = start.AddSeconds(5 * tick),
            ElapsedSeconds = 5 * tick, PrivateBytes = 128L * 1024 * 1024, CpuPercent = tick == 0 ? null : 8,
            GameRttUtc = index == 0 ? null : start.AddSeconds(5 * tick), GameRttMs = index == 0 ? null : 20,
            ActivityCycles = tick, CheckpointHash = 4_200_000_000L + tick, AcceptedInputs = 150 * tick, AuthoritativeShots = tick,
            Errors = 0, Disconnects = 0, DroppedEvents = 0
        })).ToArray();
}

SoakRunReport With(Action<SoakSample[]> mutate)
{
    var samples = Samples();
    mutate(samples);
    return SoakReport.Build(run, samples);
}
var good = With(_ => { });
Require(good.Verdict == "Passed" && good.Findings.Count == 0, "Complete run should pass.");
Require(good.HasPerformanceEvidence() && good.Players.All(p => p is { LowestWindowInputsPerSecond: 30,
    LongestGapSeconds: 5, MemoryTrendMiBPerMinute: 0, PeakGrowthMiB: 0 }), "A qualified run records its per-player baselines and weakest rate.");
Require((good with { PolicyVersion = 0 }).HasPerformanceEvidence() == false &&
    JsonSerializer.Deserialize<SoakRunReport>(JsonSerializer.Serialize(good))!.HasPerformanceEvidence(),
    "Old results stay readable but only a report with actual evidence is accepted.");
Require(good.Players[0].P95GameRttMs == null && good.Players[1].P95GameRttMs == 20, "RTT is remote-only.");
Require(good.PeakGroupPrivateMiB == 256, "Group memory should sum aligned participant readings.");
Require(SoakReport.Build(run, []).Verdict == "Inconclusive", "Absent participants cannot pass.");
Require(With(samples => { foreach (var s in samples) s.GameRttUtc = start; }).Verdict == "Inconclusive",
    "A recycled RTT reading cannot cover later sample windows.");
Require(With(samples => { foreach (var s in samples) s.GameRttUtc = s.Utc.AddSeconds(-4); }).Verdict == "Inconclusive",
    "Stale RTT cannot cover a level.");
Require(With(samples => { foreach (var s in samples) s.CpuPercent = 90; }).Verdict == "Passed",
    "Equality is within the recorded threshold.");
Require(With(samples => { foreach (var s in samples.Where(s => s.ElapsedSeconds <= 20)) s.CpuPercent = 95; }).Verdict == "Passed",
    "A short spike should not count as sustained CPU.");
Require(With(samples => { foreach (var s in samples) s.CpuPercent = 95; }).Findings
    .Any(f => f.Metric == "Sustained CPU" && f.ElapsedSeconds == 30), "Contiguous CPU breach needs a timestamp.");
Require(With(samples => { foreach (var s in samples.Where(s => s.ElapsedSeconds >= 200)) s.PrivateBytes += 300L * 1024 * 1024; })
    .Findings.Any(f => f.Metric == "Private memory growth" && f.Observed == 300), "Post-warmup growth should be in MiB.");
Require(With(samples => { foreach (var s in samples.Where(s => s.ElapsedSeconds < 30)) s.PrivateBytes = 0; }).Verdict == "Passed",
    "Warmup memory should not count towards growth.");
var drift = With(samples => { foreach (var s in samples) s.PrivateBytes += (long)s.ElapsedSeconds * 1024 * 1024; });
Require(drift.Players[0].MemoryTrendMiBPerMinute == 60 && drift.Players[0].PeakGrowthMiB == 270,
    "Trend uses elapsed time and starts after warmup.");
var recovered = With(samples =>
{
    foreach (var s in samples.Where(s => s.PlayerIndex == 1 && s.ElapsedSeconds is >= 100 and <= 145))
        s.PrivateBytes += 300L * 1024 * 1024;
});
Require(recovered.Verdict == "Failed" && recovered.Players[1].MemoryGrowthMiB == 0 &&
    recovered.Findings.Any(f => f is { Metric: "Sustained private memory growth", PlayerIndex: 1, ElapsedSeconds: 130 }),
    "A prolonged breach cannot be hidden by a final return to baseline.");
Require(With(samples => { foreach (var s in samples.Where(s => s.ElapsedSeconds == 120)) s.PrivateBytes += 300L * 1024 * 1024; }).Verdict == "Passed",
    "An isolated memory peak is distinguishable from sustained growth.");
var weak = With(samples =>
{
    foreach (var s in samples.Where(s => s.PlayerIndex == 1 && s.ElapsedSeconds is >= 60 and < 105))
        s.AcceptedInputs = 1800 + (long)s.ElapsedSeconds - 60;
});
Require(weak.Verdict == "Failed" && weak.Findings.Any(f => f is { Metric: "Confirmed input rate", Observed: 1, PlayerIndex: 1 }),
    "Continuous low activity below budget fails even if the player later recovers.");
Require(With(samples => { foreach (var s in samples.Where(s => s.ElapsedSeconds < 30)) s.AcceptedInputs = (long)s.ElapsedSeconds; }).Verdict == "Passed",
    "The warmup does not affect the post-warmup minimum input rate.");
var gap = With(samples => { foreach (var s in samples.Where(s => s.PlayerIndex == 0 && s.ElapsedSeconds is >= 100 and <= 110)) s.PrivateBytes = null; });
Require(gap.Verdict == "Inconclusive" && gap.Players[0].CoveragePercent > 90 &&
    gap.Findings.Any(f => f is { Metric: "Memory gap", Observed: 20, ElapsedSeconds: 115 }),
    "Coverage cannot hide a long continuous absence.");
Require(With(samples => { foreach (var s in samples.Where(s => s.ElapsedSeconds >= 285)) s.AcceptedInputs = null; }).Verdict == "Inconclusive",
    "A blind spot at the very end also counts.");
Require(With(samples => { foreach (var s in samples.Where(s => s.PlayerIndex == 1 && s.ElapsedSeconds == 100)) s.GameRttMs = 280; })
    .Players[1] is { P95GameRttMs: 20, P99GameRttMs: 280 }, "Tail latency is separately reported.");
Require((SoakThresholds.Default with { MinimumInputsPerSecond = 0 }).ValidationError() is not null &&
    (SoakThresholds.Default with { MinimumInputsPerSecond = double.NaN }).ValidationError() is not null, "Workload gates cannot be disabled by invalid numbers.");
Require(With(samples => { foreach (var s in samples.Where(s => s.PlayerIndex == 1)) s.GameRttMs = 251; })
    .Findings.Any(f => f.Metric == "Client p95 RTT" && f.PlayerIndex == 1), "Client aggregate should carry its own slot.");
Require(With(samples => { foreach (var s in samples.Where(s => s.ElapsedSeconds >= 60)) s.AuthoritativeShots = 12; })
    .Findings.Any(f => f.Metric == "Activity stall" && f.IsViolation), "Incrementing inputs alone cannot establish gameplay.");
Require(With(samples => { samples[^1].ActivityCycles = 1; }).Verdict == "Inconclusive", "Reset counters invalidate continuity.");
Require(With(samples => { samples[^1].DroppedEvents = 1; }).Verdict == "Inconclusive", "Lost evidence cannot pass.");
Require(With(samples => { samples[^1].Disconnects = 1; samples[^1].GameRttMs = null; }).Verdict == "Failed",
    "A confirmed disconnect takes precedence over missing measurements.");
Require(With(samples => { samples[^1].Errors = 1; }).Findings.Any(f => f.Metric == "Unity errors"), "Errors require a finding.");
run.ElapsedSeconds = 295;
Require(SoakReport.Build(run, Samples()[..^2]).Verdict == "Inconclusive", "Incomplete duration cannot pass.");
run.ElapsedSeconds = 300;
Require((SoakThresholds.Default with { MinimumCoveragePercent = 0 }).ValidationError() != null,
    "Zero required coverage must be rejected.");
Require(SoakThresholds.Default.SampleSeconds == 1 && SoakThresholds.FromJson("{}").SampleSeconds == 5,
    "New runs use one-second samples and older threshold JSON retains its original five-second cadence.");

// Upgrade a populated pre-soak schema and reopen the file through a fresh context.
var path = Path.Combine(Path.GetTempPath(), $"playtestops-soak-{Guid.NewGuid():N}.db");
var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(
    new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()).Options;
try
{
    await using (var db = new ApplicationDbContext(options))
    {
        await db.GetService<IMigrator>().MigrateAsync("20261015095111_AddUnityBuilds");
        db.Playtests.Add(new Playtest { Name = "Preserved", Description = "Before the soak migration" });
        await db.SaveChangesAsync();
        await db.Database.MigrateAsync();
        Require(await db.Playtests.AnyAsync(test => test.Name == "Preserved"), "Migration should retain the existing catalog.");
        Require(!db.Database.HasPendingModelChanges(), "The model and migration snapshot should agree.");
        db.SoakRuns.Add(run);
        await db.SaveChangesAsync();
        db.SoakRuns.Add(new SoakRun { RequestKey = "competing" });
        try { await db.SaveChangesAsync(); throw new Exception("A second active reservation was accepted."); }
        catch (DbUpdateException) { checks++; }
        db.ChangeTracker.Clear();
        var persistedRun = await db.SoakRuns.SingleAsync();
        persistedRun.State = "Finished";
        persistedRun.ReportJson = JsonSerializer.Serialize(good);
        db.SoakParticipants.Add(new() { RunId = run.Id, PlayerIndex = 1, InstanceId = "client", CleanupOutcome = "Exited" });
        var point = Samples()[^1];
        point.WorkingSetBytes = 12_345_678;
        point.GpuPercent = 0;
        db.SoakSamples.Add(point);
        db.SoakEvents.Add(new() { RunId = run.Id, Sequence = 1, Kind = "Cleanup", Utc = start });
        await db.SaveChangesAsync();
    }
    await using (var db = new ApplicationDbContext(options))
    {
        Require((await db.SoakSamples.SingleAsync()).AuthoritativeShots == 60, "Raw samples should survive a reopen.");
        var point = await db.SoakSamples.SingleAsync();
        Require(point.WorkingSetBytes == 12_345_678 && point.GpuPercent == 0,
            "Resident memory and an observed idle GPU sample must survive a reopen.");
        Require((await db.SoakSamples.SingleAsync()).CheckpointHash == 4_200_000_060L, "Full-width unsigned checkpoint hashes should survive a reopen.");
        Require((await db.SoakParticipants.SingleAsync()).CleanupOutcome == "Exited", "Cleanup receipts should persist.");
        Require((await db.SoakEvents.SingleAsync()).Kind == "Cleanup", "Timeline events should persist.");
        Require(JsonSerializer.Deserialize<SoakRunReport>((await db.SoakRuns.SingleAsync()).ReportJson)?.Verdict == "Passed",
            "The saved verdict should survive a reopen.");
        await LogPagingChecks.VerifyAsync(db, run.Id, start, Require);
        db.SoakRuns.Add(new SoakRun { RequestKey = "first" });
        try { await db.SaveChangesAsync(); throw new Exception("A duplicate request key was accepted."); }
        catch (DbUpdateException) { checks++; }
        db.ChangeTracker.Clear();
        db.SoakRuns.Add(new SoakRun { RequestKey = "next" });
        await db.SaveChangesAsync();
        Require(await db.SoakRuns.CountAsync() == 2, "A finished run should release admission for a different request.");
    }
}
finally
{
    File.Delete(path);
}
Console.WriteLine($"{checks} soak report and migration checks passed.");
