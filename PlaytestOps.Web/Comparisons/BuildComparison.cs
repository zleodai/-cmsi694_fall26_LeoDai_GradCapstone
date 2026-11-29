namespace PlaytestOps.Web.Comparisons;

public static class BuildComparison
{
    public static string? Incompatibility(ComparisonProfile baseline, ComparisonProfile candidate)
    {
        if (baseline.RunId == candidate.RunId)
            return "Select two different runs.";
        if (baseline.State != "Finished" || candidate.State != "Finished")
            return "Both runs must be finished.";
        if (!KnownMatch(baseline.ProjectId, candidate.ProjectId))
            return "The runs must belong to the same project.";
        if (!KnownMatch(baseline.Workload, candidate.Workload) || !KnownMatch(baseline.Scenario, candidate.Scenario))
            return "The runs must have the same workload and scenario.";
        if (!ValidMeasurementSetup(baseline) || !ValidMeasurementSetup(candidate))
            return "One or both runs lack a valid recorded measurement duration, cadence, coverage threshold or player count.";
        return null;
    }

    public static ComparisonResult Compare(ComparisonRun baseline, ComparisonRun candidate)
    {
        if (Incompatibility(baseline.Profile, candidate.Profile) is { } error)
            return Invalid(error);
        var end = Math.Min(baseline.Profile.ElapsedSeconds, candidate.Profile.ElapsedSeconds);
        var warmup = Math.Max(baseline.Profile.WarmupSeconds, candidate.Profile.WarmupSeconds);
        return Compare(ComparisonMeasurements.Summarize(baseline, end, warmup),
            ComparisonMeasurements.Summarize(candidate, end, warmup));
    }

    // Stage-based workloads can pass their own measured summaries. Different windows must be reaggregated first.
    public static ComparisonResult Compare(ComparisonWindowSummary baseline, ComparisonWindowSummary candidate)
    {
        if (Incompatibility(baseline.Profile, candidate.Profile) is { } error)
            return Invalid(error);
        if (baseline.StartSeconds != candidate.StartSeconds || baseline.EndSeconds != candidate.EndSeconds ||
            !double.IsFinite(baseline.StartSeconds) || !double.IsFinite(baseline.EndSeconds) ||
            baseline.StartSeconds < 0 || baseline.EndSeconds <= baseline.StartSeconds ||
            baseline.EndSeconds > Math.Min(baseline.Profile.ElapsedSeconds, candidate.Profile.ElapsedSeconds))
            return Invalid("The measurements must cover the same elapsed-time window in both runs.");
        if (!HasReadings(baseline) || !HasReadings(candidate))
            return Invalid("Both runs need recorded observations in the shared window.");

        var warnings = SetupWarnings(baseline.Profile, candidate.Profile);
        var players = new List<PlayerComparison>();
        foreach (var (first, second) in baseline.Players.Join(candidate.Players, p => p.PlayerIndex, p => p.PlayerIndex,
                     (first, second) => (first, second)).OrderBy(pair => pair.first.PlayerIndex))
        {
            if (first.Label != second.Label)
            {
                warnings.Add($"Player {first.PlayerIndex} has different roles in these runs and was excluded.");
                continue;
            }
            var metrics = CompareMetrics(first.Metrics, second.Metrics, baseline.Profile.MinimumCoveragePercent, candidate.Profile.MinimumCoveragePercent);
            if (metrics.Any(HasCoverageWarning))
                warnings.Add($"{first.Label} has insufficient or differing sample coverage. See the metric readings.");
            players.Add(new(first.PlayerIndex, first.Label, metrics));
        }
        if (players.Count == 0)
            return Invalid("The runs have no common player roles.");
        if (!players.Any(p => p.Metrics.Any(m => m.Baseline.Count > 0) && p.Metrics.Any(m => m.Candidate.Count > 0)))
            return Invalid("No common player role has recorded observations in both runs.");
        if (players.Count < Math.Max(baseline.Players.Count, candidate.Players.Count))
            warnings.Add("Only player roles present on both sides are compared.");
        return new(null, baseline.EndSeconds - baseline.StartSeconds, KnownMatch(baseline.Profile.BuildId, candidate.Profile.BuildId), warnings, players);
    }

    private static List<ComparedMetric> CompareMetrics(IReadOnlyList<MeasuredMetric> baseline, IReadOnlyList<MeasuredMetric> candidate,
        double baselineMinimumCoverage, double candidateMinimumCoverage)
    {
        var result = new List<ComparedMetric>();
        var baselineByMetric = baseline.ToDictionary(m => (m.Name, m.Unit), m => m.Reading);
        var candidateByMetric = candidate.ToDictionary(m => (m.Name, m.Unit), m => m.Reading);
        foreach (var key in baselineByMetric.Keys.Union(candidateByMetric.Keys))
        {
            var first = Qualified(baselineByMetric.GetValueOrDefault(key), baselineMinimumCoverage);
            var second = Qualified(candidateByMetric.GetValueOrDefault(key), candidateMinimumCoverage);
            double? delta = null;
            double? relative = null;
            if (first.IsAdequate && second.IsAdequate && first.Value is { } a && second.Value is { } b)
            {
                delta = b - a;
                if (a != 0) relative = 100 * delta / Math.Abs(a);
            }
            result.Add(new(key.Name, key.Unit, first, second, delta, relative));
        }
        return result;
    }

    private static MetricReading Qualified(MetricReading? reading, double minimumCoverage)
    {
        if (reading is null) return MetricReading.Unavailable("Metric was not recorded.");
        if (!reading.IsAdequate) return reading;
        if (reading.Count > 0 && reading.Value is { } value && double.IsFinite(value) &&
            reading.CoveragePercent is { } coverage && coverage >= minimumCoverage && coverage <= 100)
            return reading;
        return MetricReading.Unavailable("The summary lacks sufficient observations or coverage.", reading.Count, reading.CoveragePercent);
    }

    private static bool HasCoverageWarning(ComparedMetric metric)
    {
        var first = metric.Baseline;
        var second = metric.Candidate;
        return (first.CoveragePercent.HasValue && !first.IsAdequate) ||
            (second.CoveragePercent.HasValue && !second.IsAdequate) ||
            first.IsAdequate != second.IsAdequate ||
            Math.Abs(first.CoveragePercent.GetValueOrDefault() - second.CoveragePercent.GetValueOrDefault()) >= 5;
    }

    private static List<string> SetupWarnings(ComparisonProfile a, ComparisonProfile b)
    {
        var warnings = new List<string>();
        void Difference<T>(string label, T left, T right)
        {
            if (!EqualityComparer<T>.Default.Equals(left, right))
                warnings.Add($"{label} differs (baseline {left}, candidate {right}).");
        }
        bool MissingSetting(string label, bool missingBaseline, bool missingCandidate)
        {
            if (!missingBaseline && !missingCandidate) return false;
            var side = missingBaseline && missingCandidate ? "both runs" : missingBaseline ? "the baseline" : "the candidate";
            warnings.Add($"{label} is unknown for {side}.");
            return true;
        }
        void TextSetting(string label, string? left, string? right)
        {
            if (!MissingSetting(label, string.IsNullOrWhiteSpace(left), string.IsNullOrWhiteSpace(right)) && left != right)
                warnings.Add($"{label} differs between the baseline and candidate.");
        }

        MissingSetting("Build ID", string.IsNullOrWhiteSpace(a.BuildId), string.IsNullOrWhiteSpace(b.BuildId));
        if (a.Hardware is { } baselineMachine && b.Hardware is { } candidateMachine)
            AddMachineWarnings(warnings, baselineMachine, candidateMachine);
        else
            MissingSetting("Machine setup", a.Hardware is null, b.Hardware is null);
        TextSetting("Unity version", a.UnityVersion, b.UnityVersion);
        TextSetting("Build target", a.BuildTarget, b.BuildTarget);
        TextSetting("Build profile", a.BuildProfile, b.BuildProfile);
        TextSetting("Build configuration hash", a.BuildRevision, b.BuildRevision);
        TextSetting("Evaluation thresholds", a.Thresholds, b.Thresholds);
        if (!MissingSetting("Scenario seed", !a.Seed.HasValue, !b.Seed.HasValue))
            Difference("Scenario seed", a.Seed, b.Seed);
        Difference("Player count", a.PlayerCount, b.PlayerCount);
        Difference("Configured duration in seconds", a.ConfiguredSeconds, b.ConfiguredSeconds);
        if (Math.Abs(a.ElapsedSeconds - b.ElapsedSeconds) > 1)
            warnings.Add("Observed durations differ. Metrics use the shared elapsed-time window.");
        if (a.ElapsedSeconds + 1 < a.ConfiguredSeconds)
            warnings.Add("The baseline ended before its configured duration.");
        if (b.ElapsedSeconds + 1 < b.ConfiguredSeconds)
            warnings.Add("The candidate ended before its configured duration.");
        if (!MissingSetting("Graphics mode", !a.GraphicsEnabled.HasValue, !b.GraphicsEnabled.HasValue) && a.GraphicsEnabled != b.GraphicsEnabled)
            warnings.Add("Graphics mode differs between the baseline and candidate.");
        Difference("Sampling cadence in seconds", a.SampleSeconds, b.SampleSeconds);
        Difference("Warmup in seconds", a.WarmupSeconds, b.WarmupSeconds);
        Difference("Minimum coverage percentage", a.MinimumCoveragePercent, b.MinimumCoveragePercent);
        Difference("Recorded run outcome", a.Verdict, b.Verdict);
        return warnings;
    }

    private static void AddMachineWarnings(List<string> warnings, MachineSetup baseline, MachineSetup candidate)
    {
        static string? PositiveNumber(long? number) =>
            number is > 0 ? number.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;

        var fields = new (string Label, string? Baseline, string? Candidate)[]
        {
            ("machine identity", baseline.MachineId, candidate.MachineId),
            ("operating system", baseline.OperatingSystem, candidate.OperatingSystem),
            ("CPU model", baseline.CpuModel, candidate.CpuModel),
            ("logical CPU count", PositiveNumber(baseline.LogicalProcessors), PositiveNumber(candidate.LogicalProcessors)),
            ("physical RAM", PositiveNumber(baseline.PhysicalMemoryBytes), PositiveNumber(candidate.PhysicalMemoryBytes)),
            ("GPU models", baseline.GpuModels, candidate.GpuModels)
        };
        var differences = new List<string>();
        var missingBaseline = new List<string>();
        var missingCandidate = new List<string>();
        foreach (var field in fields)
        {
            var missingLeft = string.IsNullOrWhiteSpace(field.Baseline);
            var missingRight = string.IsNullOrWhiteSpace(field.Candidate);
            if (missingLeft) missingBaseline.Add(field.Label);
            if (missingRight) missingCandidate.Add(field.Label);
            if (!missingLeft && !missingRight && !string.Equals(field.Baseline!.Trim(), field.Candidate!.Trim(), StringComparison.OrdinalIgnoreCase))
                differences.Add(field.Label);
        }
        if (differences.Count > 0)
            warnings.Add($"Machine setup differs in {string.Join(", ", differences)}.");
        if (missingBaseline.Count > 0)
            warnings.Add($"Baseline machine setup is missing {string.Join(", ", missingBaseline)}.");
        if (missingCandidate.Count > 0)
            warnings.Add($"Candidate machine setup is missing {string.Join(", ", missingCandidate)}.");
    }

    private static bool HasReadings(ComparisonWindowSummary summary) =>
        summary.Players.Any(p => p.Metrics.Any(m => m.Reading.Count > 0));

    private static bool ValidMeasurementSetup(ComparisonProfile profile) =>
        profile.PlayerCount > 0 && double.IsFinite(profile.ElapsedSeconds) && profile.ElapsedSeconds > 0 &&
        double.IsFinite(profile.SampleSeconds) && profile.SampleSeconds > 0 &&
        double.IsFinite(profile.WarmupSeconds) && profile.WarmupSeconds >= 0 &&
        profile.MinimumCoveragePercent is > 0 and <= 100;

    private static bool KnownMatch(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.Ordinal);

    private static ComparisonResult Invalid(string error) => new(error, 0, false, [], []);
}
