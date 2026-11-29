namespace PlaytestOps.Web.Comparisons;

internal static class ComparisonMeasurements
{
    private const double BytesPerMiB = 1024d * 1024;

    internal static ComparisonWindowSummary Summarize(ComparisonRun run, double end, double warmup)
    {
        var profile = run.Profile;
        var history = run.Samples
            .Where(s => s.PlayerIndex >= 0 && s.PlayerIndex < profile.PlayerCount && s.ElapsedSeconds >= 0 && s.ElapsedSeconds <= end)
            .OrderBy(s => s.ElapsedSeconds)
            .ToLookup(s => s.PlayerIndex);
        var players = new List<MeasuredPlayer>();
        for (var index = 0; index < profile.PlayerCount; index++)
        {
            var samples = history[index].ToArray();
            var window = new MeasurementWindow(0, end, profile.SampleSeconds, profile.MinimumCoveragePercent);
            var warmWindow = window with { Start = warmup };
            var privateMemory = Values(samples, s => s.PrivateBytes / BytesPerMiB);
            var warmMemory = privateMemory.Where(p => p.Elapsed >= warmup).ToArray();
            var workingSet = Values(samples, s => s.WorkingSetBytes / BytesPerMiB);
            var cpu = Values(samples, s => Percentage(s.CpuPercent));
            var gpu = Values(samples, s => Percentage(s.GpuPercent));
            var metrics = new List<MeasuredMetric>
            {
                new("Peak private memory", "MiB", window.Measure(privateMemory, p => p.Max(s => s.Value))),
                new("Peak working set", "MiB", window.Measure(workingSet, p => p.Max(s => s.Value))),
                new("Post-warmup private memory growth", "MiB", warmWindow.Measure(warmMemory, p => p[^1].Value - p[0].Value,
                    requireBothEnds: true, requireTwoTimes: true)),
                new("Mean CPU", "%", window.Measure(cpu, p => p.Average(s => s.Value), skipInitialExpectation: true)),
                new("Mean GPU", "%", profile.GraphicsEnabled == false
                    ? MetricReading.Unavailable("Graphics were disabled for this run.")
                    : window.Measure(gpu, p => p.Average(s => s.Value), skipInitialExpectation: true)),
                new("Client p95 game RTT", "ms", index == 0
                    ? MetricReading.Unavailable("The host has no client round-trip time.")
                    : window.Measure(Values(samples.Where(FreshRtt).DistinctBy(s => s.GameRttUtc), s => s.GameRttMs), P95)),
                new("Unity errors", "count", window.Counter(Values(samples, s => s.Errors))),
                new("Unexpected disconnects", "count", window.Counter(Values(samples, s => s.Disconnects)))
            };
            players.Add(new(index, index == 0 ? "Host" : $"Client {index}", metrics));
        }
        return new(profile, 0, end, players);
    }

    private static double? Percentage(double? value) => value is >= 0 and <= 100 ? value : null;

    private static bool FreshRtt(ComparisonObservation sample) =>
        sample.GameRttUtc is { } timestamp && (sample.Utc - timestamp).TotalSeconds is >= -1 and <= 3 &&
        sample.GameRttMs is >= 0 && double.IsFinite(sample.GameRttMs.Value);

    private static double P95(Point[] points)
    {
        var ordered = points.Select(p => p.Value).Order().ToArray();
        return ordered[(int)Math.Ceiling(0.95 * ordered.Length) - 1];
    }

    private readonly record struct Point(double Elapsed, double Value);

    private static Point[] Values(IEnumerable<ComparisonObservation> samples, Func<ComparisonObservation, double?> select)
    {
        var points = new List<Point>();
        foreach (var sample in samples)
            if (select(sample) is { } value && double.IsFinite(value) && value >= 0)
                points.Add(new(sample.ElapsedSeconds, value));
        return points.ToArray();
    }

    private sealed record MeasurementWindow(double Start, double End, double Cadence, double MinimumCoverage)
    {
        public MetricReading Counter(Point[] points)
        {
            var reading = Measure(points, p => p[^1].Value, requireBothEnds: true);
            for (var i = 1; i < points.Length; i++)
                if (points[i].Value < points[i - 1].Value)
                    return MetricReading.Unavailable("The cumulative counter reset within the window.", points.Length, reading.CoveragePercent);
            return reading;
        }

        public MetricReading Measure(Point[] points, Func<Point[], double> aggregate, bool skipInitialExpectation = false,
            bool requireBothEnds = false, bool requireTwoTimes = false)
        {
            if (Start >= End)
                return MetricReading.Unavailable("The shared window ends before the post-warmup measurement can begin.");

            // Clamp the inclusive end to the final bucket. Bursts in one cadence interval cannot fill missing intervals.
            var buckets = Math.Ceiling((End - Start) / Cadence);
            var expected = Math.Max(1, buckets - (skipInitialExpectation ? 1 : 0));
            var occupied = points.Select(p => Math.Min(buckets - 1, Math.Floor((p.Elapsed - Start) / Cadence))).Distinct().Count();
            var coverage = Math.Min(100, occupied * 100 / expected);
            MetricReading Missing(string reason) => MetricReading.Unavailable(reason, points.Length, coverage);

            if (points.Length == 0)
                return Missing("No valid observations in the window.");
            if (coverage < MinimumCoverage)
                return Missing($"Coverage is below the run's {MinimumCoverage:0.##}% requirement.");
            if (requireTwoTimes && points[^1].Elapsed <= points[0].Elapsed)
                return Missing("At least two different post-warmup sample times are needed.");
            // The sampler runs once per cadence, with scheduler jitter. Allow a quarter cadence of slack at each edge.
            if (requireBothEnds && (points[0].Elapsed - Start > Cadence * 1.25 || End - points[^1].Elapsed > Cadence * 1.25))
                return Missing("A reading near each end of the window is required.");
            return new(aggregate(points), points.Length, coverage, true, null);
        }
    }
}
