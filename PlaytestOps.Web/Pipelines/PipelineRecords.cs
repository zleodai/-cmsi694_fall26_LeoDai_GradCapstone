using System.Text.Json;
using Microsoft.EntityFrameworkCore;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("PipelineRulesVerification")]

namespace PlaytestOps.Web.Pipelines;

public sealed class PipelineRuleRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string BindingId { get; set; } = "";
    public string BindingIdentity { get; set; } = "";
    public string Branch { get; set; } = "";
    public bool Enabled { get; set; }
    public string Plan { get; set; } = "[]";
    public long? Cursor { get; set; }
    public string? ScanError { get; set; }
    public int Version { get; set; }
    public PipelineStep[] ReadPlan() => JsonSerializer.Deserialize<PipelineStep[]>(Plan)!;
}

public sealed class PipelineRunRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string RuleId { get; set; } = "";
    public string RuleName { get; set; } = "";
    public string BindingId { get; set; } = "";
    public string BindingIdentity { get; set; } = "";
    public string Branch { get; set; } = "";
    public long Revision { get; set; }
    public string Status { get; set; } = "Queued";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public string? Message { get; set; }
    public List<PipelineStepRecord> Steps { get; set; } = [];
}

public sealed class PipelineStepRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string RunId { get; set; } = "";
    public int Ordinal { get; set; }
    public string Kind { get; set; } = "";
    public string Definition { get; set; } = "";
    public string Status { get; set; } = "Queued";
    public long? ExpectedTarget { get; set; }
    public long? TargetRevision { get; set; }
    public string? Message { get; set; }
    public string? ReportUrl { get; set; }
    public string? BuildId { get; set; }
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }

    public PipelineStep ReadStep() => JsonSerializer.Deserialize<PipelineStep>(Definition)!;
}

internal static class PipelineSchema
{
    public static void Configure(ModelBuilder model)
    {
        model.Entity<PipelineRuleRecord>().Property(r => r.Version).IsConcurrencyToken();
        var runs = model.Entity<PipelineRunRecord>();
        runs.HasIndex(r => new { r.RuleId, r.BindingIdentity, r.Branch, r.Revision }).IsUnique();
        runs.HasIndex(r => new { r.Status, r.CreatedUtc });
        runs.HasOne<PipelineRuleRecord>().WithMany().HasForeignKey(r => r.RuleId).OnDelete(DeleteBehavior.Restrict);
        runs.HasMany(r => r.Steps).WithOne().HasForeignKey(s => s.RunId);
        model.Entity<PipelineStepRecord>().HasIndex(s => new { s.RunId, s.Ordinal }).IsUnique();
    }
}
