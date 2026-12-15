using System.Text.Json;

namespace PlaytestOps.Web.Soaks;

public sealed class SoakRun
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string RequestKey { get; set; } = "";
    public string BuildId { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string Scenario { get; set; } = "arena-activity-v1";
    public string GroupId { get; set; } = "";
    public int PlayerCount { get; set; }
    public int DurationMinutes { get; set; }
    public int Seed { get; set; }
    public bool GraphicsEnabled { get; set; }
    public string ThresholdsJson { get; set; } = SoakThresholds.Default.ToJson();
    public string? MachineSetupJson { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public double ElapsedSeconds { get; set; }
    public string State { get; set; } = "Starting";
    public string Verdict { get; set; } = "";
    public string StopReason { get; set; } = "";
    public string CleanupOutcome { get; set; } = "";
    public string ReportJson { get; set; } = "";
    // A filtered unique index reserves this single slot through cleanup.
    public int AdmissionSlot { get; private set; } = 1;
}

public sealed class SoakParticipant
{
    public string RunId { get; set; } = "";
    public int PlayerIndex { get; set; }
    public string InstanceId { get; set; } = "";
    public string Role { get; set; } = "";
    public int? ProcessId { get; set; }
    public DateTime? ProcessStartedUtc { get; set; }
    public DateTime? ReadyUtc { get; set; }
    public DateTime? ExitedUtc { get; set; }
    public int? ExitCode { get; set; }
    public string CleanupOutcome { get; set; } = "";
}

public sealed class SoakSample
{
    public string RunId { get; set; } = "";
    public int PlayerIndex { get; set; }
    public int Sequence { get; set; }
    public DateTime Utc { get; set; }
    public double ElapsedSeconds { get; set; }
    public long? PrivateBytes { get; set; }
    public long? WorkingSetBytes { get; set; }
    public double? CpuPercent { get; set; }
    public double? GpuPercent { get; set; }
    public double? GameRttMs { get; set; }
    public DateTime? GameRttUtc { get; set; }
    public long? ActivityCycles { get; set; }
    public long? CheckpointHash { get; set; }
    public long? AcceptedInputs { get; set; }
    public long? AuthoritativeShots { get; set; }
    public int? Errors { get; set; }
    public int? Disconnects { get; set; }
    public int? DroppedEvents { get; set; }
}

public sealed class SoakEvent
{
    public string RunId { get; set; } = "";
    public int Sequence { get; set; }
    public int? PlayerIndex { get; set; }
    public DateTime Utc { get; set; }
    public double ElapsedSeconds { get; set; }
    public string Kind { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed record SoakThresholds
{
    public static readonly SoakThresholds Default = new() { SampleSeconds = 1 };
    // Older threshold JSON may omit the cadence. Those runs sampled every five seconds.
    public int SampleSeconds { get; init; } = 5;
    public int WarmupSeconds { get; init; } = 30;
    public double MemoryGrowthMiB { get; init; } = 256;
    public double CpuPercent { get; init; } = 90;
    public int CpuWindowSeconds { get; init; } = 30;
    public double ClientP95RttMs { get; init; } = 250;
    public int ActivityStallSeconds { get; init; } = 30;
    public int AllowedErrors { get; init; }
    public int AllowedDisconnects { get; init; }
    public double MinimumCoveragePercent { get; init; } = 90;
    public double MinimumInputsPerSecond { get; init; } = 10;

    public string ToJson() => JsonSerializer.Serialize(this);

    public static SoakThresholds FromJson(string json)
    {
        var thresholds = JsonSerializer.Deserialize<SoakThresholds>(json)
            ?? throw new JsonException("Missing soak thresholds.");
        if (thresholds.ValidationError() is { } error) throw new JsonException(error);
        return thresholds;
    }

    public string? ValidationError()
    {
        if (SampleSeconds <= 0 || WarmupSeconds < 0 || CpuWindowSeconds < SampleSeconds ||
            ActivityStallSeconds < SampleSeconds)
            return "Use a positive cadence and evaluation windows at least one sample long.";
        if (!double.IsFinite(MemoryGrowthMiB) || MemoryGrowthMiB < 0 ||
            !double.IsFinite(ClientP95RttMs) || ClientP95RttMs < 0)
            return "Memory growth and RTT limits must be finite and nonnegative.";
        if (!double.IsFinite(CpuPercent) || CpuPercent is < 0 or > 100 ||
            !double.IsFinite(MinimumCoveragePercent) || MinimumCoveragePercent is <= 0 or > 100)
            return "CPU and minimum coverage must be valid percentages, with positive minimum coverage.";
        if (AllowedErrors < 0 || AllowedDisconnects < 0) return "Event limits must be nonnegative.";
        if (!double.IsFinite(MinimumInputsPerSecond) || MinimumInputsPerSecond <= 0)
            return "Minimum accepted inputs per second must be a positive number.";
        return null;
    }
}
