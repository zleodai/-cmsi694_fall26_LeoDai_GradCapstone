namespace PlaytestOps.Web.Loads;

public sealed class LoadRun
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string RequestKey { get; set; } = "";
    public string BuildId { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string State { get; set; } = "Starting";
    public string Verdict { get; set; } = "";
    public string StopReason { get; set; } = "";
    public string CleanupOutcome { get; set; } = "";
    public string LimitSource { get; set; } = "";
    public string ConfigurationJson { get; set; } = "";
    public string ReportJson { get; set; } = "";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
}

public sealed class LoadSample
{
    public string RunId { get; set; } = "";
    public int Sequence { get; set; }
    public int Target { get; set; }
    public string Phase { get; set; } = "";
    public DateTime Utc { get; set; }
    public double ElapsedSeconds { get; set; }
    public string ObservationsJson { get; set; } = "";
}

public sealed record LoadRequest(string RequestKey, string BuildId, int[] Targets, int HoldSeconds,
    int SettleSeconds, int JoinBatchSize, int JoinIntervalSeconds, int Seed, LoadThresholds Thresholds,
    bool GraphicsEnabled = false);

public sealed record LoadStartResult(string? RunId, string? Error, int Status = 200);

public sealed record LoadConfiguration(int[] Targets, int HoldSeconds, int SettleSeconds, int JoinBatchSize,
    int JoinIntervalSeconds, int Seed, LoadThresholds Thresholds, bool GraphicsEnabled)
{
    public string Scenario { get; init; } = "arena-load-v1";
    public string Topology { get; init; } = "Local playable host and KCP clients on the same machine";
    public string Machine { get; init; } = Environment.MachineName;
    public int LogicalProcessors { get; init; } = Environment.ProcessorCount;

    public string? ValidationError()
    {
        if (Targets.Length == 0 || Targets[0] < 2 || Targets.Zip(Targets.Skip(1)).Any(pair => pair.First >= pair.Second))
            return "Enter increasing total player counts, starting at two or more.";
        if (HoldSeconds is < 5 or > 1800 || SettleSeconds is < 0 or > 300 ||
            JoinBatchSize < 1 || JoinIntervalSeconds is < 0 or > 60)
            return "Use holds of 5–1800 seconds, settling of 0–300 seconds, a positive batch size and a 0–60 second join interval.";
        if ((long)Targets.Length * (HoldSeconds + SettleSeconds) > 7200)
            return "The combined settling and hold time must fit within two hours.";
        return Thresholds.ValidationError();
    }
}

public sealed record LoadThresholds
{
    public double CpuPercent { get; init; } = 90;
    public double ServerPrivateMiB { get; init; } = 2048;
    public double ClientP95RttMs { get; init; } = 150;
    public int AllowedErrors { get; init; }
    public int MinimumInputs { get; init; } = 1;
    public int MinimumShots { get; init; } = 1;
    public const double MinimumCoveragePercent = 90;

    public string? ValidationError() => !double.IsFinite(CpuPercent) || CpuPercent is <= 0 or > 100 ||
        !double.IsFinite(ServerPrivateMiB) || ServerPrivateMiB <= 0 ||
        !double.IsFinite(ClientP95RttMs) || ClientP95RttMs <= 0 ||
        AllowedErrors < 0 || MinimumInputs < 1 || MinimumShots < 0
        ? "Use positive finite resource and latency limits, positive minimum input count and nonnegative error/shot counts."
        : null;
}

public sealed record LoadReport(int HighestConnected, int HighestSustained, int HighestPassing,
    int? FirstFailedTarget, LoadStageResult[] Stages, LoadParticipantResult[] Participants);

public sealed record LoadStageResult(int Target, string Phase, int Connected, int Active, double MeasuredSeconds,
    double CoveragePercent, double? HostCpuPercent, double? HostPrivateMiB, double? WorstClientP95RttMs,
    int Errors, string Verdict, string Reason)
{
    public double? GroupCpuPercent { get; init; }
    public double? GroupPrivateMiB { get; init; }
    public int? MinimumReady { get; init; }
    public double? AcceptedInputsPerSecond { get; init; }
    public double? AttemptedInputsPerSecond { get; init; }
    public double? AuthoritativeShotsPerSecond { get; init; }
    public int? LowestServerTickRate { get; init; }
    public double? PeakAverageServerNetworkUpdateMs { get; init; }
    public double MeasuredPlayerMinutes { get; init; }
    public double? ErrorsPerPlayerMinute { get; init; }
    public DateTime? MeasurementStartedUtc { get; init; }
}

public sealed record LoadParticipantResult(int Index, string InstanceId, string Role, int? ProcessId,
    int? ExitCode, string Cleanup)
{
    public DateTime? ProcessStartedUtc { get; init; }
}
