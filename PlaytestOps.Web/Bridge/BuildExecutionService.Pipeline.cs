using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Models;

namespace PlaytestOps.Web.Bridge;

public sealed partial class BuildExecutionService
{
    // Batch builds have no paired session. Register only completed builds whose
    // Editor manifest matches this invocation and the exact player on disk.
    internal async Task<BuildRequestResult> RegisterPipelineBuildAsync(string projectId, string workspace,
        string buildId, string sourceRevision, DateTime requestedAt, CancellationToken ct)
    {
        if (!Guid.TryParseExact(projectId, "N", out _) || !Guid.TryParseExact(buildId, "N", out _) ||
            !BuildConfigurationService.Revision(sourceRevision) || !Path.IsPathFullyQualified(workspace))
            return new(null, "Invalid pipeline build identity.");

        var output = Path.GetFullPath(Path.Combine(workspace, "Builds", "PlaytestOps", buildId));
        var manifestPath = Path.Combine(output, "build-manifest.json");
        var executable = Path.Combine(output, "Player.exe");
        try
        {
            Streaming.StreamingArtifactValidator.CheckOrdinaryPath(manifestPath);
            Streaming.StreamingArtifactValidator.CheckOrdinaryPath(executable);
            Streaming.StreamingArtifactValidator.CheckOrdinaryPath(Path.Combine(output, ".playtestops-build"));
            await using var manifestFile = File.OpenRead(manifestPath);
            if (manifestFile.Length is <= 0 or > 8 * 1024 * 1024)
                return new(null, "The pipeline build manifest is empty or oversized.");
            using var manifest = await JsonDocument.ParseAsync(manifestFile, new JsonDocumentOptions { MaxDepth = 16 }, ct);
            var root = manifest.RootElement;
            var started = root.GetProperty("requestedUtc").GetDateTimeOffset().UtcDateTime;
            var finished = root.GetProperty("finishedUtc").GetDateTimeOffset().UtcDateTime;
            var duration = root.GetProperty("durationSeconds").GetDouble();
            var bytes = root.GetProperty("totalBytes").GetInt64();
            var warnings = root.GetProperty("totalWarnings").GetInt32();
            var revision = root.GetProperty("revision").GetString();
            var unityVersion = root.GetProperty("unityVersion").GetString();
            var profile = root.GetProperty("profilePath").GetString();
            if (root.GetProperty("protocolVersion").GetInt32() != 1 || root.GetProperty("buildId").GetString() != buildId ||
                !BuildConfigurationService.Revision(revision) || root.GetProperty("sourceRevision").GetString() != sourceRevision ||
                root.GetProperty("activeTarget").GetString() != "StandaloneWindows64" ||
                root.GetProperty("result").GetString() != "Succeeded" || root.GetProperty("totalErrors").GetInt32() != 0 ||
                root.GetProperty("artifactListTruncated").GetBoolean() || bytes <= 0 || warnings < 0 ||
                !double.IsFinite(duration) || duration < 0 || !Metadata(unityVersion, 64) || !Metadata(profile, 1024) ||
                started < requestedAt || finished < started || finished > DateTime.UtcNow)
                return new(null, "The Unity build manifest does not match the current successful Windows64 invocation.");

            var artifact = root.GetProperty("artifacts").EnumerateArray()
                .Single(item => item.GetProperty("path").GetString() == "Player.exe");
            await using var player = File.OpenRead(executable);
            if (player.Length == 0 || artifact.GetProperty("bytes").GetInt64() != player.Length ||
                !string.Equals(artifact.GetProperty("sha256").GetString(),
                    Convert.ToHexString(await SHA256.HashDataAsync(player, ct)), StringComparison.OrdinalIgnoreCase))
                return new(null, "Player.exe failed verification against the Unity build manifest.");

            await registry.CatalogGate.WaitAsync(ct);
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var existing = await db.UnityBuilds.AsNoTracking().SingleOrDefaultAsync(build => build.Id == buildId, ct);
                if (existing is not null)
                    return existing.State == "Succeeded" && existing.ProjectId == projectId && existing.Revision == revision &&
                        existing.OutputPath == output && existing.SessionId == ""
                        ? new(buildId, null) : new(null, "The build ID already belongs to another invocation.");

                var projectName = await db.UnityProjects.Where(project => project.Id == projectId)
                    .Select(project => project.Name).SingleOrDefaultAsync(ct);
                db.UnityBuilds.Add(new UnityBuild
                {
                    Id = buildId,
                    RequestKey = buildId,
                    ProjectId = projectId,
                    ProjectName = projectName ?? Path.GetFileName(Path.TrimEndingDirectorySeparator(workspace)),
                    Revision = revision!,
                    State = "Succeeded",
                    Phase = "Completed",
                    Message = "Pipeline batch build completed. Verified Player.exe against the Unity artifact manifest.",
                    RequestedAt = requestedAt,
                    FinishedAt = finished,
                    LastUpdateAt = DateTime.UtcNow,
                    UnityVersion = unityVersion!,
                    ActiveTarget = "StandaloneWindows64",
                    ProfilePath = profile!,
                    OutputPath = output,
                    ExecutablePath = executable,
                    ManifestPath = manifestPath,
                    DurationSeconds = duration,
                    TotalBytes = bytes,
                    TotalWarnings = warnings
                });
                await db.SaveChangesAsync(ct);
                return new(buildId, null);
            }
            finally { registry.CatalogGate.Release(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            return new(null, "The pipeline build manifest or player could not be verified. See the Unity build evidence.");
        }
    }
}
