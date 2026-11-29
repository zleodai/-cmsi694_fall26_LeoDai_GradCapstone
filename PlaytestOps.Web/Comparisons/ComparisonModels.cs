namespace PlaytestOps.Web.Comparisons;

public sealed record ComparisonProfile
{
    public string RunId { get; init; } = "";
    public string BuildId { get; init; } = "";
    public string ProjectId { get; init; } = "";
    public string Workload { get; init; } = "";
    public string Scenario { get; init; } = "";
    public string State { get; init; } = "";
    public string Verdict { get; init; } = "";
    public int? Seed { get; init; }
    public int PlayerCount { get; init; }
    public double ConfiguredSeconds { get; init; }
    public double ElapsedSeconds { get; init; }
    public bool? GraphicsEnabled { get; init; }
    public double SampleSeconds { get; init; }
    public double WarmupSeconds { get; init; } = 30;
    public double MinimumCoveragePercent { get; init; } = 90;
    public string? Thresholds { get; init; }
    public string? UnityVersion { get; init; }
    public string? BuildTarget { get; init; }
    public string? BuildProfile { get; init; }
    public string? BuildRevision { get; init; }
    public MachineSetup? Hardware { get; init; }
}

public sealed record ComparisonObservation
{
    public int PlayerIndex { get; init; }
    public double ElapsedSeconds { get; init; }
    public DateTime Utc { get; init; }
    public long? PrivateBytes { get; init; }
    public long? WorkingSetBytes { get; init; }
    public double? CpuPercent { get; init; }
    public double? GpuPercent { get; init; }
    public double? GameRttMs { get; init; }
    public DateTime? GameRttUtc { get; init; }
    public int? Errors { get; init; }
    public int? Disconnects { get; init; }
}

public sealed record ComparisonRun(ComparisonProfile Profile, IReadOnlyList<ComparisonObservation> Samples);

public sealed record MetricReading(double? Value, int Count, double? CoveragePercent, bool IsAdequate, string? Reason)
{
    public static MetricReading Unavailable(string reason, int count = 0, double? coveragePercent = null) =>
        new(null, count, coveragePercent, false, reason);
}

// A workload adapter may supply measurements already aggregated over this exact elapsed-time window.
// Metric names and units must describe the same statistic on both sides.
public sealed record MeasuredMetric(string Name, string Unit, MetricReading Reading);
public sealed record MeasuredPlayer(int PlayerIndex, string Label, IReadOnlyList<MeasuredMetric> Metrics);
public sealed record ComparisonWindowSummary(ComparisonProfile Profile, double StartSeconds, double EndSeconds,
    IReadOnlyList<MeasuredPlayer> Players);

public sealed record ComparedMetric(string Name, string Unit, MetricReading Baseline, MetricReading Candidate,
    double? Delta, double? RelativeDeltaPercent);
public sealed record PlayerComparison(int PlayerIndex, string Label, IReadOnlyList<ComparedMetric> Metrics);
public sealed record ComparisonResult(string? Error, double WindowSeconds, bool SameBuild,
    IReadOnlyList<string> Warnings, IReadOnlyList<PlayerComparison> Players);
