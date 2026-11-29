namespace PlaytestOps.Web.Soaks;

public sealed record SoakFinding(int? PlayerIndex, string Metric, double? Observed, double? Limit,
    string Unit, double ElapsedSeconds, string Message, bool IsViolation);

public sealed record SoakPlayerSummary(int PlayerIndex, int SampleCount, int ExpectedSamples,
    double CoveragePercent, double? PeakPrivateMiB, double? MemoryGrowthMiB, double? MeanCpuPercent,
    double? P95GameRttMs, long? ActivityCycles, int? Errors, int? Disconnects);

public sealed record SoakRunReport(string Verdict, IReadOnlyList<SoakPlayerSummary> Players,
    IReadOnlyList<SoakFinding> Findings, double? PeakGroupPrivateMiB);

public static class SoakReport
{
    private const double BytesPerMiB = 1024d * 1024;

    public static SoakRunReport Build(SoakRun run, IReadOnlyList<SoakSample> samples)
    {
        var thresholds = SoakThresholds.FromJson(run.ThresholdsJson);
        var duration = run.DurationMinutes * 60d;
        var expected = Math.Max(1, (int)Math.Ceiling(duration / thresholds.SampleSeconds));
        var measured = samples.Where(sample => sample.RunId == run.Id && sample.PlayerIndex >= 0 &&
            sample.PlayerIndex < run.PlayerCount && sample.ElapsedSeconds >= 0 && double.IsFinite(sample.ElapsedSeconds))
            .OrderBy(sample => sample.ElapsedSeconds).ToArray();
        var findings = new List<SoakFinding>();
        var players = new List<SoakPlayerSummary>();
        if (run.ElapsedSeconds < duration)
            findings.Add(new(null, "Duration", run.ElapsedSeconds, duration, "s", run.ElapsedSeconds,
                "Run ended before the requested measurement duration.", false));
        for (var index = 0; index < run.PlayerCount; index++)
        {
            var history = measured.Where(sample => sample.PlayerIndex == index).ToArray();
            players.Add(MeasurePlayer(index, history, thresholds, expected, run.ElapsedSeconds, findings));
        }
        var peakGroupMiB = measured.Where(sample => sample.PrivateBytes >= 0)
            .GroupBy(sample => sample.Sequence)
            .Where(tick => tick.Count() == run.PlayerCount && tick.Select(s => s.PlayerIndex).Distinct().Count() == run.PlayerCount)
            .Select(tick => (double?)tick.Sum(s => s.PrivateBytes!.Value / BytesPerMiB)).Max();
        var verdict = findings.Any(finding => finding.IsViolation) ? "Failed"
            : findings.Count > 0 ? "Inconclusive" : "Passed";
        return new(verdict, players, findings, peakGroupMiB);
    }

    private static SoakPlayerSummary MeasurePlayer(int index, SoakSample[] history,
        SoakThresholds limits, int expected, double measurementEnd, List<SoakFinding> findings)
    {
        double elapsed = history.LastOrDefault()?.ElapsedSeconds ?? 0;
        void Finding(string metric, double? observed, double? limit, string unit, string message,
            bool violation, double? at = null) =>
            findings.Add(new(index, metric, observed, limit, unit, at ?? elapsed, message, violation));

        // Count occupied cadence windows, so repeated or bursty packets cannot inflate coverage.
        double Coverage(string metric, IEnumerable<SoakSample> valid, int expectedCount)
        {
            var count = valid.Select(sample => Math.Min(expected - 1,
                    (int)Math.Floor(sample.ElapsedSeconds / limits.SampleSeconds))).Distinct().Count();
            var percent = Math.Min(100, 100d * count / Math.Max(1, expectedCount));
            if (percent < limits.MinimumCoveragePercent)
                Finding(metric + " coverage", percent, limits.MinimumCoveragePercent, "%",
                    "Too few measurement windows contained valid observations.", false);
            return percent;
        }

        var memory = history.Where(sample => sample.PrivateBytes >= 0).ToArray();
        var cpu = history.Where(sample => sample.CpuPercent is >= 0 and <= 100).ToArray();
        var gameplay = history.Where(HasCounters).ToArray();
        double coverage = Math.Min(Coverage("Memory", memory, expected),
            Coverage("CPU", cpu, expected - 1)); // first observation establishes the CPU baseline
        coverage = Math.Min(coverage, Coverage("Gameplay", gameplay, expected));
        double? p95 = null;
        if (index > 0)
        {
            var rtt = history.Where(FreshRtt).DistinctBy(sample => sample.GameRttUtc).ToArray();
            coverage = Math.Min(coverage, Coverage("RTT", rtt, expected));
            if (rtt.Length > 0)
            {
                var sorted = rtt.Select(sample => sample.GameRttMs!.Value).Order().ToArray();
                p95 = sorted[(int)Math.Ceiling(sorted.Length * 0.95) - 1];
                if (p95 > limits.ClientP95RttMs)
                    Finding("Client p95 RTT", p95, limits.ClientP95RttMs, "ms",
                        "The client's 95th percentile gameplay RTT exceeded its limit.", true);
            }
        }

        var warm = memory.Where(sample => sample.ElapsedSeconds >= limits.WarmupSeconds).ToArray();
        double? growth = null;
        if (warm.Length >= 2 && warm[^1].ElapsedSeconds > warm[0].ElapsedSeconds)
        {
            growth = (warm[^1].PrivateBytes!.Value - warm[0].PrivateBytes!.Value) / BytesPerMiB;
            if (growth > limits.MemoryGrowthMiB)
                Finding("Private memory growth", growth, limits.MemoryGrowthMiB, "MiB",
                    "Private memory increased past the limit from the first post-warmup reading to the last.", true);
        }
        else Finding("Private memory growth", null, null, "MiB",
            "The growth window needs at least two post-warmup readings.", false);

        var highCpu = SustainedCpuBreach(history, limits);
        if (highCpu != null)
            Finding("Sustained CPU", highCpu.CpuPercent, limits.CpuPercent, "%",
                $"CPU exceeded the limit for at least {limits.CpuWindowSeconds} consecutive seconds.",
                true, highCpu.ElapsedSeconds);

        var stall = ActivityStall(gameplay, limits, out var discontinuity);
        if (stall is not null)
            Finding("Activity stall", stall.Value.Seconds, limits.ActivityStallSeconds, "s",
                "Completed cycles or server-confirmed input and shots stopped progressing.", true, stall.Value.At);
        if (gameplay.Length > 0 && (gameplay[0].ElapsedSeconds > limits.ActivityStallSeconds ||
            measurementEnd - gameplay[^1].ElapsedSeconds > limits.ActivityStallSeconds))
            discontinuity = true;
        if (discontinuity)
            Finding("Gameplay continuity", null, null, "", "A counter reset or an observation gap prevents proving continuous activity.", false);
        if (gameplay.Length > 0 && (gameplay[^1].ActivityCycles <= 0 ||
            gameplay[^1].AcceptedInputs <= 0 || gameplay[^1].AuthoritativeShots <= 0))
            Finding("Activity evidence", null, null, "", "A completed cycle, accepted input or authoritative shot was never observed.", false);

        int? errors = gameplay.Select(sample => sample.Errors).Max();
        int? disconnects = gameplay.Select(sample => sample.Disconnects).Max();
        var errorBreach = history.FirstOrDefault(sample => sample.Errors > limits.AllowedErrors);
        if (errorBreach != null)
            Finding("Unity errors", errorBreach.Errors, limits.AllowedErrors, "errors",
                "Cumulative Unity errors exceeded the allowance.", true, errorBreach.ElapsedSeconds);
        var leave = history.FirstOrDefault(sample => sample.Disconnects > limits.AllowedDisconnects);
        if (leave != null)
            Finding("Unexpected disconnects", leave.Disconnects, limits.AllowedDisconnects, "disconnects",
                "Unexpected gameplay disconnects exceeded the allowance.", true, leave.ElapsedSeconds);
        var lost = history.FirstOrDefault(sample => sample.DroppedEvents > 0);
        if (lost != null)
            Finding("Dropped events", lost.DroppedEvents, 0, "events",
                "The runtime reported event loss.", false, lost.ElapsedSeconds);

        return new(index, history.Length, expected, coverage, memory.Max(s => s.PrivateBytes) / BytesPerMiB,
            growth, cpu.Average(s => s.CpuPercent), p95, gameplay.Max(s => s.ActivityCycles), errors, disconnects);
    }

    private static bool HasCounters(SoakSample sample) => sample.ActivityCycles >= 0 && sample.AcceptedInputs >= 0 &&
        sample.AuthoritativeShots >= 0 && sample.Errors >= 0 && sample.Disconnects >= 0 && sample.DroppedEvents >= 0;

    private static bool FreshRtt(SoakSample sample)
    {
        if (sample.GameRttUtc is not { } source || sample.GameRttMs is not >= 0 || !double.IsFinite(sample.GameRttMs.Value))
            return false;
        var age = sample.Utc - source;
        return age.TotalSeconds is >= -1 and <= 3;
    }

    private static SoakSample? SustainedCpuBreach(SoakSample[] history, SoakThresholds limits)
    {
        double? first = null;
        double? previous = null;
        foreach (var sample in history)
        {
            if (sample.CpuPercent is >= 0 and <= 100 && sample.CpuPercent > limits.CpuPercent)
            {
                if (first == null || sample.ElapsedSeconds - previous > 2 * limits.SampleSeconds)
                    first = sample.ElapsedSeconds;
                if (sample.ElapsedSeconds - first >= limits.CpuWindowSeconds) return sample;
            }
            else first = null;
            previous = sample.ElapsedSeconds;
        }
        return null;
    }

    private static (double Seconds, double At)? ActivityStall(SoakSample[] samples, SoakThresholds limits,
        out bool discontinuity)
    {
        discontinuity = false;
        if (samples.Length < 2) return null;
        var previous = samples[0];
        double lastCycle = previous.ElapsedSeconds, lastInput = lastCycle, lastShot = lastCycle;
        (double, double)? failure = null;
        foreach (var sample in samples.Skip(1))
        {
            if (sample.ActivityCycles < previous.ActivityCycles || sample.AuthoritativeShots < previous.AuthoritativeShots ||
                sample.AcceptedInputs < previous.AcceptedInputs || sample.Errors < previous.Errors ||
                sample.Disconnects < previous.Disconnects || sample.DroppedEvents < previous.DroppedEvents ||
                sample.ElapsedSeconds - previous.ElapsedSeconds > limits.ActivityStallSeconds)
            {
                discontinuity = true;
                lastCycle = lastInput = lastShot = sample.ElapsedSeconds;
            }
            if (sample.ActivityCycles > previous.ActivityCycles) lastCycle = sample.ElapsedSeconds;
            if (sample.AcceptedInputs > previous.AcceptedInputs) lastInput = sample.ElapsedSeconds;
            if (sample.AuthoritativeShots > previous.AuthoritativeShots) lastShot = sample.ElapsedSeconds;
            var stalled = sample.ElapsedSeconds - Math.Min(lastCycle, Math.Min(lastInput, lastShot));
            if (stalled > limits.ActivityStallSeconds) failure ??= (stalled, sample.ElapsedSeconds);
            previous = sample;
        }
        return failure;
    }
}
