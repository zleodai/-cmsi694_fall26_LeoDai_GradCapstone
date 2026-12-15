namespace PlaytestOps.Web.Loads;

internal sealed class LoadStageMeasurement(LoadStageResult initial, LoadConfiguration config, int[]? priorErrors = null)
{
    // Charge join and settle errors to this stage, including errors on newly launched clients.
    // Incumbent players carry forward only errors already counted by the previous stage.
    private readonly LoadPlayerActivity[] activity = Enumerable.Range(0, initial.Target)
        .Select(i => new LoadPlayerActivity(i, priorErrors?.ElementAtOrDefault(i) ?? 0)).ToArray();
    public int[] CumulativeErrors => activity.Select(player => player.CumulativeErrors).ToArray();
    private readonly Queue<int> tickWindow = [];
    private int lastSecond = -1;
    private int serverRosterCoverage;
    private int serverResourceCoverage;
    private int serverTickCoverage;
    private int connected;
    private int? minimumConnected;
    private int? minimumReady;
    private double? hostPeakCpu, hostPeakPrivateMiB, groupPeakCpu, groupPeakPrivateMiB;
    private double? minimumAvailableRamMiB, minimumAvailableCommitMiB;
    private double lastRosterAt, lastResourceAt, longestHostGap;
    private int? lowestTickRate;
    private double? lowestWindowTickRate, lowestTickWindowEnd, peakAverageUpdateMs;
    private double longestTickGap, lastTickTime;
    private int previousReady;
    private double previousTime;
    private double observedPlayerSeconds;
    private bool previousRosterObserved;
    private bool invalidRoster;

    public void Add(LoadObservation observation, double elapsed)
    {
        // Count distinct scheduled seconds. A late sample in the penultimate second must not
        // displace the final observation or truncate all cumulative input/shot deltas.
        var second = (int)Math.Floor(Math.Min(elapsed, config.HoldSeconds));
        if (second <= lastSecond) return;
        lastSecond = second;
        if (observation.RosterObserved)
        {
            longestHostGap = Math.Max(longestHostGap, elapsed - lastRosterAt);
            lastRosterAt = elapsed;
            connected = observation.Connected;
            serverRosterCoverage++;
            minimumConnected = Math.Min(minimumConnected ?? connected, connected);
        }
        var ready = Math.Min(observation.Ready, connected);
        if (observation.RosterObserved) minimumReady = Math.Min(minimumReady ?? ready, ready);
        if (observation.RosterObserved && previousRosterObserved && elapsed - previousTime <= 2)
            observedPlayerSeconds += Math.Min(previousReady, ready) * (elapsed - previousTime);
        previousRosterObserved = observation.RosterObserved;
        previousReady = ready;
        previousTime = elapsed;

        var players = observation.Players;
        if (players.Length > initial.Target || players.Any(p => p.Index < 0 || p.Index >= initial.Target) ||
            players.Select(p => p.Index).Distinct().Count() != players.Length)
        {
            invalidRoster = true;
            return;
        }
        var host = players.FirstOrDefault(p => p.Index == 0);
        if (observation.Machine is { AvailablePhysicalBytes: >= 0, AvailableCommitBytes: >= 0 } machine)
        {
            var ram = machine.AvailablePhysicalBytes / (1024d * 1024);
            var commit = machine.AvailableCommitBytes / (1024d * 1024);
            minimumAvailableRamMiB = Math.Min(minimumAvailableRamMiB ?? ram, ram);
            minimumAvailableCommitMiB = Math.Min(minimumAvailableCommitMiB ?? commit, commit);
        }
        if (host?.CpuPercent is >= 0 and <= 100) hostPeakCpu = Max(hostPeakCpu, host.CpuPercent.Value);
        if (host?.PrivateBytes is >= 0) hostPeakPrivateMiB = Max(hostPeakPrivateMiB, host.PrivateBytes.Value / (1024d * 1024));
        if (host is { CpuPercent: >= 0 and <= 100, PrivateBytes: >= 0 })
        {
            serverResourceCoverage++;
            longestHostGap = Math.Max(longestHostGap, elapsed - lastResourceAt);
            lastResourceAt = elapsed;
        }
        if (host?.ServerNetworkUpdateMs is > 0 and double updateMs && double.IsFinite(updateMs))
            peakAverageUpdateMs = Max(peakAverageUpdateMs, updateMs);
        if (players.Length == initial.Target && players.All(p => p.CpuPercent is >= 0 and <= 100))
            groupPeakCpu = Max(groupPeakCpu, players.Sum(p => p.CpuPercent!.Value));
        if (players.Length == initial.Target && players.All(p => p.PrivateBytes is >= 0))
            groupPeakPrivateMiB = Max(groupPeakPrivateMiB, players.Sum(p => p.PrivateBytes!.Value / (1024d * 1024)));

        foreach (var player in players)
        {
            if (!activity[player.Index].Add(player, second, elapsed)) continue;
            if (player is { Index: 0, Ready: true, ServerTickRate: >= 0 }) RecordTick(player.ServerTickRate.Value, elapsed);
        }
    }

    private void RecordTick(int tick, double elapsed)
    {
        serverTickCoverage++;
        lowestTickRate = Math.Min(lowestTickRate ?? tick, tick);
        longestTickGap = Math.Max(longestTickGap, elapsed - lastTickTime);
        lastTickTime = elapsed;
        tickWindow.Enqueue(tick);
        if (tickWindow.Count < LoadPerformance.WindowSeconds) return;
        var mean = tickWindow.Average();
        if (lowestWindowTickRate == null || mean < lowestWindowTickRate)
        {
            lowestWindowTickRate = mean;
            lowestTickWindowEnd = elapsed;
        }
        tickWindow.Dequeue();
    }

    public LoadStageResult Evaluate(double elapsed, bool complete)
    {
        var expected = complete ? config.HoldSeconds + 1 : Math.Max(1, lastSecond + 1);
        var tickCoverage = 100d * serverTickCoverage / expected;
        var covered = Math.Min(Math.Min(serverRosterCoverage, serverResourceCoverage),
            Math.Min(serverTickCoverage, activity.Min(p => p.Coverage)));
        var coverage = 100d * covered / expected;
        var limits = config.Thresholds;
        var active = activity.Count(p => p.Active(elapsed, limits));
        var errorCount = activity.Sum(p => p.Errors);
        var measured = complete ? activity.Select(p => p.Result(expected, elapsed, limits)).ToArray() : null;
        var players = measured?.Select(p => p.Metrics).ToArray();
        var result = initial with
        {
            Connected = connected, Active = active, MeasuredSeconds = elapsed,
            CoveragePercent = Math.Round(coverage, 1), HostCpuPercent = hostPeakCpu, HostPrivateMiB = hostPeakPrivateMiB,
            WorstClientP95RttMs = players == null ? activity.Max(p => p.P95RttMs) : players.Max(p => p.P95RttMs),
            Errors = errorCount, MinimumReady = minimumReady,
            GroupCpuPercent = groupPeakCpu, GroupPrivateMiB = groupPeakPrivateMiB,
            AcceptedInputsPerSecond = elapsed > 0 ? activity.Sum(p => (double)p.Inputs) / elapsed : null,
            AttemptedInputsPerSecond = elapsed > 0 && activity.All(p => p.Attempts.HasValue)
                ? activity.Sum(p => (double)p.Attempts!.Value) / elapsed : null,
            AuthoritativeShotsPerSecond = elapsed > 0 ? activity.Sum(p => (double)p.Shots) / elapsed : null,
            LowestServerTickRate = lowestTickRate, PeakAverageServerNetworkUpdateMs = peakAverageUpdateMs,
            MeasuredPlayerMinutes = observedPlayerSeconds / 60,
            ErrorsPerPlayerMinute = observedPlayerSeconds > 0 ? errorCount * 60 / observedPlayerSeconds : null,
            Performance = players == null ? null : new(LoadPerformance.CurrentPolicy, tickCoverage,
                lowestWindowTickRate, lowestTickWindowEnd, players)
            {
                MinimumAvailableRamMiB = minimumAvailableRamMiB,
                MinimumAvailableCommitMiB = minimumAvailableCommitMiB
            }
        };
        if (measured == null) return result;

        result = result with { Phase = "Measured" };
        if (minimumConnected.HasValue && minimumConnected != initial.Target)
            return result with { Verdict = "Workload not achieved", Reason = $"The server confirmed as few as {minimumConnected} of {initial.Target} players during the hold." };

        var breaches = new List<string>();
        if (hostPeakCpu > limits.CpuPercent) breaches.Add($"Host CPU reached {hostPeakCpu:0.#}% (limit {limits.CpuPercent:0.#}%).");
        if (hostPeakPrivateMiB > limits.ServerPrivateMiB) breaches.Add($"Host private memory reached {hostPeakPrivateMiB:0.#} MiB (limit {limits.ServerPrivateMiB:0.#} MiB).");
        if (errorCount > limits.AllowedErrors) breaches.Add($"The game reported {errorCount} errors (limit {limits.AllowedErrors}).");
        if (lowestWindowTickRate < limits.MinimumServerTickRate)
            breaches.Add($"Server ticks averaged {lowestWindowTickRate:0.#} Hz by {lowestTickWindowEnd:0.#} s (minimum {limits.MinimumServerTickRate} Hz).");

        var missing = measured.FirstOrDefault(p => p.Missing).Metrics;
        var affected = measured.Where(p => !p.Missing && p.Metrics.Issue != null).Select(p => p.Metrics).ToArray();
        if (affected.Length > 0)
        {
            var first = affected[0];
            breaches.Add($"{Name(first.Index)} {first.Issue}. {affected.Length} of {initial.Target} players fell outside the limits.");
        }
        if (breaches.Count > 0)
            return result with { Verdict = active < initial.Target && affected.Length > 0 ? "Workload not achieved" : "Threshold exceeded",
                Reason = string.Join(" ", breaches) };

        string? gap = null;
        if (invalidRoster || elapsed < config.HoldSeconds || elapsed - previousTime > LoadPerformance.WindowSeconds)
            gap = "The roster was inconsistent or the hold was not observed for its full duration.";
        else if (tickCoverage < LoadThresholds.MinimumCoveragePercent || lowestWindowTickRate == null ||
            Math.Max(longestTickGap, elapsed - lastTickTime) > LoadPerformance.WindowSeconds)
            gap = $"Tick coverage was {tickCoverage:0.#}%. Check the host adapter and continuous tick samples.";
        else if (missing != null)
            gap = $"{Name(missing.Index)} · {missing.Issue}. Check the player adapter and diagnostics.";
        else if (coverage < LoadThresholds.MinimumCoveragePercent)
            gap = $"Only {coverage:0.#}% of required host roster or resource samples were present.";
        else if (Math.Max(longestHostGap, elapsed - Math.Min(lastResourceAt, lastRosterAt)) > LoadPerformance.WindowSeconds)
            gap = $"The host roster or resource measurements had a gap longer than {LoadPerformance.WindowSeconds} s.";
        if (gap != null) return result with { Verdict = "Insufficient data", Reason = gap };
        return result with { Verdict = "Passed", Reason = "Roster, sustained inputs, server ticks and resource limits passed." };
    }

    private static string Name(int index) => index == 0 ? "Host" : $"Client {index}";
    private static double Max(double? prior, double value) => prior is double previous ? Math.Max(previous, value) : value;
}
