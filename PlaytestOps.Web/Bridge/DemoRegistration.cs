using System.Text.Json;
using PlaytestOps.Web.Models;
using PlaytestOps.Web.Streaming;

namespace PlaytestOps.Web.Bridge;

// A local startup option, never an HTTP import endpoint. Trust the same build evidence as a pipeline.
internal static class DemoRegistration
{
    private const string ProjectId = "ee33b3eebd294483bf3d7f5ab29836d0";
    internal const string BuildMessage = "PlaytestOps Arena sample. Verified the published Windows build and runtime files.";
    internal const string ProtectedMessage = "The sample is managed by the demo launcher. Start without -Demo to use your own builds.";

    internal static bool IsSample(UnityBuild build) => build.ProjectId == ProjectId && build.Message == BuildMessage;

    internal static async Task<string> RegisterAsync(IServiceProvider services, string directory, CancellationToken ct)
    {
        var receipt = Path.Combine(directory, "demo.json");
        StreamingArtifactValidator.CheckOrdinaryPath(receipt);
        await using var file = File.OpenRead(receipt);
        if (file.Length is <= 0 or > 1024) throw new InvalidDataException("Invalid Arena receipt.");
        using var json = await JsonDocument.ParseAsync(file, new JsonDocumentOptions { MaxDepth = 2 }, ct);
        var build = json.RootElement.GetProperty("buildId").GetString() ?? "";
        var revision = json.RootElement.GetProperty("revision").GetString() ?? "";
        var result = await services.GetRequiredService<BuildExecutionService>().RegisterPipelineBuildAsync(
            ProjectId, directory, build, revision, DateTime.UnixEpoch, ct, demo: true);
        if (result.Error is not null) throw new InvalidDataException("Cannot load the Arena demo. " + result.Error);

        using var player = await services.GetRequiredService<StreamingArtifactValidator>().ValidateAsync(build, ct);
        if (!player.SupportsArenaKcp || !player.SupportsSoak || !player.LoadPlayerLimit.HasValue)
            throw new InvalidDataException("Rebuild the Arena sample with KCP streaming, load and soak support.");
        return build;
    }
}
