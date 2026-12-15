using System.Text.Json;

namespace PlaytestOps.Web.Pipelines;

// All files are shipped with the runner and are installed only in its disposable copy.
internal static class PipelineReleaseTools
{
    internal const string SceneChecks = "PlaytestOps.ReleaseChecks.PlayerBuildScenes";
    private const string EditorPackage = "com.playtestops.editor";

    internal static Task InstallSceneChecksAsync(PipelineUnityWorkspace copy, CancellationToken ct)
        => ExtractAsync("PipelineChecks/", Path.Combine(copy.ProjectPath, "Assets", "PlaytestOpsRunnerChecks"), ct);

    internal static async Task EnsureBuildDriverAsync(PipelineUnityWorkspace copy, CancellationToken ct)
    {
        var packages = Path.Combine(copy.ProjectPath, "Packages");
        var destination = Path.Combine(packages, EditorPackage);
        if (Directory.Exists(destination)) return;
        // Keep the project's selected driver, including Git, registry, local and transitive dependencies.
        foreach (var name in new[] { "manifest.json", "packages-lock.json" })
        {
            var path = Path.Combine(packages, name);
            if (!File.Exists(path)) continue;
            await using var stream = File.OpenRead(path);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (document.RootElement.TryGetProperty("dependencies", out var dependencies) &&
                dependencies.TryGetProperty(EditorPackage, out _)) return;
        }
        await ExtractAsync("PipelineEditor/", destination, ct);
    }

    private static async Task ExtractAsync(string prefix, string destination, CancellationToken ct)
    {
        if (Path.Exists(destination) || File.Exists(destination + ".meta"))
            throw new InvalidDataException($"Pipeline tooling conflicts with a project asset at {Path.GetFileName(destination)}.");
        var assembly = typeof(PipelineReleaseTools).Assembly;
        var names = assembly.GetManifestResourceNames().Where(name => name.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        if (names.Length == 0) throw new InvalidOperationException("The runner is missing its Unity release tools.");
        foreach (var name in names)
        {
            var path = Path.Combine(destination, name[prefix.Length..].Replace('\\', '/'));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var source = assembly.GetManifestResourceStream(name)!;
            await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await source.CopyToAsync(target, ct);
        }
    }
}
