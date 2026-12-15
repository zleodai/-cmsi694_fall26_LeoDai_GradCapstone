namespace PlaytestOps.Web.Loads;

// Delta counters must use the same pair of samples. Carrying totals forward from the previous
// stage, or comparing the first attempted input to a different baseline, can hide a dead player.
internal sealed class LoadPlayerActivity(int index, int priorErrors)
{
    private readonly record struct Reading(int Second, double Time, long Inputs, int Attempts);
    private readonly Queue<Reading> window = [];
    private readonly List<double> rtt = [];
    private Reading? first, latest;
    private DateTimeOffset? lastRtt;
    private DateTimeOffset? lastTelemetry;
    private double lastInput;
    private double longestIdle;
    private double longestGap;
    private double lastCovered;
    private int covered;
    private long firstShots;
    private string? discontinuity;
    private double? weakestRate, weakestAcceptance;
    private double rateAt, acceptanceAt;

    public long Inputs => latest?.Inputs - first?.Inputs ?? 0;
    public int? Attempts => latest?.Attempts - first?.Attempts;
    public long Shots { get; private set; }
    public int Errors { get; private set; }
    public int CumulativeErrors => priorErrors + Errors;
    public int Coverage => covered;
    public double? P95RttMs => rtt.Count < 3 ? null : rtt.Order().ElementAt((int)Math.Ceiling(rtt.Count * 0.95) - 1);

    public bool Add(LoadPlayerObservation player, int second, double elapsed)
    {
        // Exports from before source timestamps were added can still be replayed.
        if (player.TelemetryUtc is { } stamp)
        {
            if (stamp <= lastTelemetry) return false;
            lastTelemetry = stamp;
        }
        if (player.Errors is >= 0 and int errors)
        {
            if (errors < CumulativeErrors) discontinuity = "the cumulative error count reset";
            Errors = Math.Max(Errors, errors - priorErrors);
        }
        if (player.DroppedEvents > 0) discontinuity = "the game dropped diagnostic events";
        if (!player.Ready || player.Inputs is not long inputs || inputs < 0 ||
            player.AttemptedInputs is not int attempts || attempts < 0 || player.DroppedEvents is not >= 0 ||
            player.Shots is not long shots || shots < 0 || player.Errors is not >= 0) return false;

        if (latest is { } prior && (inputs < prior.Inputs || attempts < prior.Attempts || shots - firstShots < Shots))
            discontinuity = "a cumulative gameplay counter reset";
        if (index == 0 || NewRtt(player))
        {
            covered++;
            longestGap = Math.Max(longestGap, elapsed - lastCovered);
            lastCovered = elapsed;
        }

        var reading = new Reading(second, elapsed, inputs, attempts);
        if (first == null)
        {
            firstShots = shots;
            first = reading;
            lastInput = elapsed;
        }
        else if (inputs > latest!.Value.Inputs)
        {
            longestIdle = Math.Max(longestIdle, elapsed - lastInput);
            lastInput = elapsed;
        }
        latest = reading;
        Shots = Math.Max(0, shots - firstShots);
        // About five seconds per rolling window. Use actual elapsed time for the rate and
        // retain the previous endpoint if a single sample is missing at a window boundary.
        window.Enqueue(reading);
        while (window.Peek().Second <= second - LoadPerformance.WindowSeconds)
        {
            var start = window.Dequeue();
            var seconds = elapsed - start.Time;
            if (seconds <= 0) continue;
            var count = inputs - start.Inputs;
            var rate = count / seconds;
            if (count > 0 && attempts == start.Attempts)
                discontinuity = "confirmed inputs advanced for a full window while attempted inputs were frozen";
            var percent = Acceptance(count, attempts - start.Attempts);
            if (weakestRate == null || rate < weakestRate) { weakestRate = rate; rateAt = elapsed; }
            if (percent.HasValue && (weakestAcceptance == null || percent < weakestAcceptance))
            {
                weakestAcceptance = percent;
                acceptanceAt = elapsed;
            }
        }
        return true;
    }

    private bool NewRtt(LoadPlayerObservation player)
    {
        if (player.GameRttMs is not double ms || !double.IsFinite(ms) || ms < 0 ||
            player.GameRttUtc is not { } source || source <= lastRtt) return false;
        lastRtt = source;
        rtt.Add(ms);
        return true;
    }

    // The authoritative counter arrives asynchronously. An extra confirmation at the start
    // of a window may produce a ratio just over 100%, but never proves over-acceptance.
    private static double? Acceptance(long inputs, int? attempts) =>
        attempts > 0 ? Math.Clamp(100d * inputs / attempts.Value, 0, 100) : null;

    public bool Active(double elapsed, LoadThresholds limits) =>
        Inputs >= limits.MinimumInputs && Shots >= limits.MinimumShots && Math.Max(longestIdle, elapsed - lastInput) <= 10;

    public (LoadPlayerPerformance Metrics, bool Missing) Result(int expected, double elapsed, LoadThresholds limits)
    {
        var coverage = 100d * covered / expected;
        var gap = Math.Max(longestGap, elapsed - lastCovered);
        var interval = latest?.Time - first?.Time;
        double? rate = interval > 0 ? Inputs / interval.Value : null;
        double? offered = interval > 0 ? Attempts / interval.Value : null;
        var percent = Acceptance(Inputs, Attempts);
        var p95 = P95RttMs;
        var issue = discontinuity;
        if (coverage < LoadThresholds.MinimumCoveragePercent || (index > 0 && p95 is null))
            issue ??= $"only {coverage:0.#}% fresh input, error and RTT coverage";
        if (gap > LoadPerformance.WindowSeconds)
            issue ??= $"a {gap:0.#} s telemetry gap spans an entire workload window";
        if (rate is null || weakestRate is null || (Inputs > 0 && (percent is null || weakestAcceptance is null)))
            issue ??= "the hold lacks a full window of attempted and accepted input measurements";
        bool missing = issue != null;
        if (!Active(elapsed, limits))
            issue ??= $"recorded {Inputs} accepted inputs and {Shots} shots, with up to {Math.Max(longestIdle, elapsed - lastInput):0.#} s idle";
        if (offered < limits.MinimumInputsPerSecond && rate < limits.MinimumInputsPerSecond)
            issue ??= $"attempted only {offered:0.##} inputs/s (minimum confirmed rate {limits.MinimumInputsPerSecond:0.##}/s). Check the load generator";
        if (rate < limits.MinimumInputsPerSecond && percent < limits.MinimumAcceptancePercent)
            issue ??= $"confirmed {rate:0.##} of {offered:0.##} inputs/s ({percent:0.##}% acceptance). Check the client and server input counters";
        if (weakestRate < limits.MinimumInputsPerSecond)
            issue ??= $"dropped to {weakestRate:0.##} inputs/s by {rateAt:0.#} s (minimum {limits.MinimumInputsPerSecond:0.##})";
        if (rate < limits.MinimumInputsPerSecond)
            issue ??= $"averaged {rate:0.##} inputs/s (minimum {limits.MinimumInputsPerSecond:0.##})";
        if (weakestAcceptance < limits.MinimumAcceptancePercent)
            issue ??= $"confirmed {weakestAcceptance:0.##}% of inputs by {acceptanceAt:0.#} s (minimum {limits.MinimumAcceptancePercent:0.##}%)";
        if (percent < limits.MinimumAcceptancePercent)
            issue ??= $"confirmed {percent:0.##}% of inputs overall (minimum {limits.MinimumAcceptancePercent:0.##}%)";
        if (p95 > limits.ClientP95RttMs)
            issue ??= $"reached {p95:0.##} ms p95 RTT (limit {limits.ClientP95RttMs:0.##} ms)";
        return (new(index, coverage, rate, percent, weakestRate, weakestAcceptance, p95, gap, issue)
            { AttemptsPerSecond = offered }, missing);
    }
}
