using System.Security.Cryptography;
using PlaytestOps.Web.Workloads;

namespace PlaytestOps.Web.Pipelines;

public sealed record PipelineBinding(string Id, string ProjectId, string Repository, string Workspace, string UnityExe, string[] Branches);
public sealed record PipelineStep(string Kind, string? Target = null, int[]? Players = null, int Minutes = 10,
    string? Filter = null, WorkloadProfile? Profile = null);
public sealed record PipelineRuleInput(string Name, string BindingId, string Branch, bool Enabled, PipelineStep[] Steps);
public sealed record PipelineChange(long Number, string Branch);
// A null content hash identifies a versioned directory, including empty directories.
public sealed record PipelineInput(string RelativePath, HashAlgorithmName HashAlgorithm = default, string? ContentHash = null);
public sealed record PipelineActionContext(PipelineBinding Binding, string Branch, long Revision, string RunId, string StepId, string? BuildId,
    string EvidenceDirectory, IReadOnlyList<PipelineInput> Inputs);
public sealed record PipelineActionResult(bool Passed, string Message, string? BuildId = null, string? ReportUrl = null);
public interface IPipelineSource {
 Task<long> HeadAsync(PipelineBinding binding,string branch,CancellationToken ct);
 Task<IReadOnlyList<PipelineChange>> ChangesAsync(PipelineBinding binding,string branch,long after,CancellationToken ct);
 Task<IReadOnlyList<PipelineInput>> PrepareAsync(PipelineBinding binding,string branch,long revision,CancellationToken ct);
 Task<long> PromoteAsync(PipelineBinding binding,string sourceBranch,long sourceRevision,string targetBranch,long expectedTarget,string operationId,CancellationToken ct);
 // Read-only. A result certifies the source/target merge link and matching trees, including an equivalent target head.
 Task<long?> ReconcilePromotionAsync(PipelineBinding binding,string sourceBranch,long sourceRevision,string targetBranch,long expectedTarget,string operationId,CancellationToken ct);
}
public interface IPipelineActions {
 Task<PipelineActionResult> ExecuteAsync(PipelineStep step,PipelineActionContext context,CancellationToken ct);
}
