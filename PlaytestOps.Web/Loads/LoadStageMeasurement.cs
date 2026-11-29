namespace PlaytestOps.Web.Loads;

internal sealed class LoadStageMeasurement(LoadStageResult initial, LoadConfiguration config)
{
    private readonly Dictionary<int, PlayerActivity> activity = [];
    private readonly Dictionary<int, int> playerCoverage = [];
    private int samples;
    private int serverRosterCoverage;
    private int serverResourceCoverage;
    private int connected;
    private int minimumReady = int.MaxValue;
    private double? hostPeakCpu;
    private double? hostPeakPrivateMiB;
    private double? groupPeakCpu;
    private double? groupPeakPrivateMiB;
    private int? lowestTickRate;
    private double? peakAverageUpdateMs;
    private int previousReady;
    private double previousTime;
    private double observedPlayerSeconds;
    private bool previousRosterObserved;

    public void Add(LoadObservation observation, double elapsed)
    {
        samples++;
        if (observation.RosterObserved)
        {
            connected = observation.Connected;
            serverRosterCoverage++;
            minimumReady = Math.Min(minimumReady, connected);
        }
        var ready = Math.Min(observation.Ready, connected);
        if (observation.RosterObserved && previousRosterObserved && elapsed - previousTime <= 2)
            observedPlayerSeconds += Math.Min(previousReady, ready) * (elapsed - previousTime);
        previousRosterObserved = observation.RosterObserved;
        previousReady = ready;
        previousTime = elapsed;
        var host = observation.Players.FirstOrDefault(player => player.Index == 0);
        if (host?.CpuPercent is double cpu) hostPeakCpu = Max(hostPeakCpu, cpu);
        if (host?.PrivateBytes is long bytes) hostPeakPrivateMiB = Max(hostPeakPrivateMiB, bytes / (1024d * 1024));
        if (host?.ServerTickRate is > 0 and int tickRate) lowestTickRate = Math.Min(lowestTickRate ?? tickRate, tickRate);
        if (host?.ServerNetworkUpdateMs is > 0 and double updateMs) peakAverageUpdateMs = Max(peakAverageUpdateMs, updateMs);
        if (observation.Players.Length == initial.Target && observation.Players.All(player => player.CpuPercent.HasValue))
            groupPeakCpu = Max(groupPeakCpu, observation.Players.Sum(player => player.CpuPercent!.Value));
        if (observation.Players.Length == initial.Target && observation.Players.All(player => player.PrivateBytes.HasValue))
            groupPeakPrivateMiB = Max(groupPeakPrivateMiB, observation.Players.Sum(player => player.PrivateBytes!.Value) / (1024d * 1024));
        if (host is { CpuPercent: not null, PrivateBytes: not null }) serverResourceCoverage++;

        foreach (var player in observation.Players)
        {
            if (!player.Ready || player.Inputs is not long inputs || player.Shots is not long shots || player.Errors is not int errors)
                continue;
            if (player.Index == 0 || player.GameRttMs.HasValue)
                playerCoverage[player.Index] = playerCoverage.GetValueOrDefault(player.Index) + 1;
            if (!activity.TryGetValue(player.Index, out var counters))
            {
                counters = new(inputs, shots, errors);
                activity.Add(player.Index, counters);
            }
            counters.Update(player, inputs, shots, errors, elapsed);
        }
    }

    public LoadStageResult Evaluate(double elapsed, bool complete)
    {
        var expectedSamples = Math.Floor(Math.Min(elapsed, config.HoldSeconds)) + 1;
        // Validate the weakest individual stream. Gaps in different clients' streams must not compound into one global gap.
        var covered = Math.Min(Math.Min(serverRosterCoverage, serverResourceCoverage),
            Enumerable.Range(0, initial.Target).Min(index => playerCoverage.GetValueOrDefault(index)));
        var coverage = 100 * covered / Math.Max(samples, expectedSamples);
        var active = activity.Values.Count(player => player.Active(elapsed, config.Thresholds));
        var errorCount = activity.Values.Sum(player => player.Errors);
        var worstRtt = activity.Values.Select(player => player.PercentileRtt()).Max();
        var result = initial with { Connected = connected, Active = active, MeasuredSeconds = elapsed,
            CoveragePercent = Math.Round(coverage, 1), HostCpuPercent = hostPeakCpu, HostPrivateMiB = hostPeakPrivateMiB,
            WorstClientP95RttMs = worstRtt, Errors = errorCount, MinimumReady = minimumReady == int.MaxValue ? null : minimumReady,
            GroupCpuPercent = groupPeakCpu, GroupPrivateMiB = groupPeakPrivateMiB,
            AcceptedInputsPerSecond = elapsed > 0 ? activity.Values.Sum(player => player.Inputs) / elapsed : null,
            AttemptedInputsPerSecond = elapsed > 0 && activity.Count == initial.Target && activity.Values.All(player => player.AttemptedInputs.HasValue)
                ? activity.Values.Sum(player => player.AttemptedInputs!.Value) / elapsed : null,
            AuthoritativeShotsPerSecond = elapsed > 0 ? activity.Values.Sum(player => player.Shots) / elapsed : null,
            LowestServerTickRate = lowestTickRate, PeakAverageServerNetworkUpdateMs = peakAverageUpdateMs,
            MeasuredPlayerMinutes = observedPlayerSeconds / 60,
            ErrorsPerPlayerMinute = observedPlayerSeconds > 0 ? errorCount * 60 / observedPlayerSeconds : null };
        if (!complete) return result;

        result = result with { Phase = "Measured" };
        if (minimumReady != int.MaxValue && minimumReady != initial.Target)
            return result with { Verdict = "Workload not achieved", Reason = "The complete roster was not observed throughout the hold." };
        if (coverage < LoadThresholds.MinimumCoveragePercent || activity.Count != initial.Target ||
            activity.Count(pair => pair.Key > 0 && pair.Value.RttCount >= 3) != initial.Target - 1 ||
            activity.Values.Any(player => player.LostDiagnosticEvents))
            return result with { Verdict = "Insufficient data", Reason = "The hold lacked enough fresh process, gameplay, RTT or error observations." };
        if (active != initial.Target)
            return result with { Verdict = "Workload not achieved", Reason = $"{active} of {initial.Target} players met the activity requirements." };

        var limits = config.Thresholds;
        var breaches = new List<string>();
        if (hostPeakCpu > limits.CpuPercent) breaches.Add("Server process CPU exceeded its limit.");
        if (hostPeakPrivateMiB > limits.ServerPrivateMiB) breaches.Add("Server private memory exceeded its limit.");
        if (worstRtt > limits.ClientP95RttMs) breaches.Add("At least one client exceeded the p95 game RTT limit.");
        if (errorCount > limits.AllowedErrors) breaches.Add("Game errors exceeded the allowed count.");
        return breaches.Count > 0
            ? result with { Verdict = "Threshold exceeded", Reason = string.Join(" ", breaches) }
            : result with { Verdict = "Passed", Reason = "The active roster held and all configured limits passed." };
    }

    private static double Max(double? prior, double value) => prior is double previous ? Math.Max(previous, value) : value;

    private sealed class PlayerActivity(long firstInputs, long firstShots, int firstErrors)
    {
        private readonly Dictionary<DateTimeOffset, double> rtt = [];
        private double lastInputTime;
        private int? initialDropped;
        private int? firstAttempted;
        private double maximumInactive;
        private int samples;
        public long Inputs { get; private set; }
        public double? AttemptedInputs { get; private set; }
        public long Shots { get; private set; }
        public int Errors { get; private set; }
        public int RttCount => rtt.Count;
        public bool LostDiagnosticEvents { get; private set; }

        public void Update(LoadPlayerObservation player, long inputs, long shots, int errors, double elapsed)
        {
            if (samples++ == 0) lastInputTime = elapsed;
            if (inputs - firstInputs > Inputs)
            {
                maximumInactive = Math.Max(maximumInactive, elapsed - lastInputTime);
                lastInputTime = elapsed;
            }
            Inputs = Math.Max(Inputs, inputs - firstInputs);
            firstAttempted ??= player.AttemptedInputs;
            if (firstAttempted is int attemptedBaseline && player.AttemptedInputs is int attempted && attempted >= attemptedBaseline)
                AttemptedInputs = attempted - attemptedBaseline;
            Shots = Math.Max(Shots, shots - firstShots);
            Errors = Math.Max(Errors, errors - firstErrors);
            initialDropped ??= player.DroppedEvents;
            LostDiagnosticEvents |= player.DroppedEvents > initialDropped;
            if (player.GameRttMs is double value && player.GameRttUtc is { } timestamp) rtt.TryAdd(timestamp, value);
        }

        public bool Active(double elapsed, LoadThresholds thresholds) => Inputs >= thresholds.MinimumInputs &&
            Shots >= thresholds.MinimumShots && Math.Max(maximumInactive, elapsed - lastInputTime) <= 10;

        public double? PercentileRtt() => rtt.Count < 3 ? null : rtt.Values.Order().ElementAt((int)Math.Ceiling(rtt.Count * 0.95) - 1);
    }
}
