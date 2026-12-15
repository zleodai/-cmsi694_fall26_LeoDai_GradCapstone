namespace PlaytestOps.Web.Soaks;

internal static class SoakTrends
{
    public static (double Seconds, double End) LongestGap(IEnumerable<SoakSample> valid, double end)
    {
        double previous = 0, longest = 0, at = 0;
        foreach (var s in valid)
        {
            var gap = s.ElapsedSeconds - previous;
            if (gap > longest) (longest, at) = (gap, s.ElapsedSeconds);
            previous = s.ElapsedSeconds;
        }
        return end - previous > longest ? (end - previous, end) : (longest, at);
    }

    public static SoakSample? Sustained(IEnumerable<SoakSample> history, Func<SoakSample, bool> exceeded, SoakThresholds limits)
    {
        double? first = null;
        double previous = 0;
        foreach (var sample in history)
        {
            if (!exceeded(sample)) first = null;
            else
            {
                if (first == null || sample.ElapsedSeconds - previous > 2d * limits.SampleSeconds)
                    first = sample.ElapsedSeconds;
                if (sample.ElapsedSeconds - first >= limits.CpuWindowSeconds) return sample;
            }
            previous = sample.ElapsedSeconds;
        }
        return null;
    }

    // Least squares against elapsed seconds (not sample count). This describes drift over the
    // entire post-warmup period. A rising process-level trend alone cannot identify a leak.
    public static double? MemorySlope(SoakSample[] warm)
    {
        if (warm.Length < 2) return null;
        var meanTime = warm.Average(s => s.ElapsedSeconds);
        var meanBytes = warm.Average(s => (double)s.PrivateBytes!.Value);
        double covariance = 0, variance = 0;
        foreach (var sample in warm)
        {
            var dt = sample.ElapsedSeconds - meanTime;
            covariance += dt * (sample.PrivateBytes!.Value - meanBytes);
            variance += dt * dt;
        }
        return variance > 0 ? covariance / variance * 60 / (1024 * 1024) : null;
    }

    // Advance each endpoint once, even for the longest runs. Ignore partial windows and
    // never span a counter reset or long data gap when deriving a rate.
    public static (double? Rate, double? At) LowestInputRate(SoakSample[] gameplay, SoakThresholds limits, double maxGap)
    {
        double? lowest = null, at = null;
        int first = 0;
        for (int i = 0; i < gameplay.Length; i++)
        {
            var current = gameplay[i];
            if (current.ElapsedSeconds < limits.WarmupSeconds) { first = i + 1; continue; }
            if (i > first && (current.ElapsedSeconds - gameplay[i - 1].ElapsedSeconds > maxGap ||
                current.AcceptedInputs < gameplay[i - 1].AcceptedInputs)) first = i;
            while (first < i && current.ElapsedSeconds - gameplay[first + 1].ElapsedSeconds >= limits.ActivityStallSeconds)
                first++;
            var span = current.ElapsedSeconds - gameplay[first].ElapsedSeconds;
            if (span < limits.ActivityStallSeconds) continue;
            var rate = (current.AcceptedInputs!.Value - gameplay[first].AcceptedInputs!.Value) / span;
            if (lowest == null || rate < lowest) (lowest, at) = (rate, current.ElapsedSeconds);
        }
        return (lowest, at);
    }
}
