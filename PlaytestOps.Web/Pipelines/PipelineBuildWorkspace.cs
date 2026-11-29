using System.Text.Json;
using PlaytestOps.Web.Streaming;

namespace PlaytestOps.Web.Pipelines;

// Unity imports and build processors may persist project settings. Only the
// scheduler-verified input tree is copied; Unity never opens that workspace.
internal sealed class PipelineBuildWorkspace : IDisposable
{
    private static readonly HashSet<string> GeneratedRootDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Library", "Temp", "Obj", "Logs", "UserSettings", "Build", "Builds", "MemoryCaptures", "Recordings", ".vs", ".idea"
    };
    private static readonly HashSet<string> SourceControlMetadata = new(StringComparer.OrdinalIgnoreCase)
    {
        ".plastic", ".git", ".svn", ".hg"
    };

    private PipelineBuildWorkspace(string path) => ProjectPath = path;

    public string ProjectPath { get; }

    public static async Task<PipelineBuildWorkspace> CreateAsync(string workspace, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        StreamingArtifactValidator.CheckOrdinaryPath(workspace);
        var builds = Path.Combine(workspace, "Builds");
        Directory.CreateDirectory(builds);
        StreamingArtifactValidator.CheckOrdinaryPath(builds);
        // Same volume as the final build, so publication is a directory rename.
        var scratch = Path.Combine(builds, ".p-" + Guid.NewGuid().ToString("N")[..12]);
        if (Path.Exists(scratch)) throw new IOException("The isolated Unity build folder already exists.");
        Directory.CreateDirectory(scratch);
        var owned = new PipelineBuildWorkspace(scratch);
        try
        {
            await CopyInputsAsync(new DirectoryInfo(workspace), scratch, projectRoot: true, ct);
            await ValidateLocalPackagesAsync(scratch, ct);
            return owned;
        }
        catch
        {
            owned.Dispose();
            throw;
        }
    }

    private static async Task CopyInputsAsync(DirectoryInfo source, string destination, bool projectRoot, CancellationToken ct)
    {
        foreach (var entry in source.EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if (SourceControlMetadata.Contains(entry.Name) ||
                (projectRoot && (GeneratedRootDirectories.Contains(entry.Name) ||
                    entry.Extension.ToLowerInvariant() is ".csproj" or ".sln" or ".slnx" or ".user" or ".tmp")))
                continue;

            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"A Unity build input is a linked path: {entry.Name}.");

            var target = Path.Combine(destination, entry.Name);
            if (entry is DirectoryInfo directory)
            {
                Directory.CreateDirectory(target);
                await CopyInputsAsync(directory, target, projectRoot: false, ct);
                continue;
            }

            await using var input = new FileStream(entry.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                128 * 1024, FileOptions.Asynchronous);
            await input.CopyToAsync(output, ct);
        }
    }

    private static async Task ValidateLocalPackagesAsync(string project, CancellationToken ct)
    {
        var packages = Path.Combine(project, "Packages");
        foreach (var name in new[] { "manifest.json", "packages-lock.json" })
        {
            var path = Path.Combine(packages, name);
            if (!File.Exists(path)) continue;
            await using var stream = File.OpenRead(path);
            using var manifest = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!manifest.RootElement.TryGetProperty("dependencies", out var dependencies)) continue;
            foreach (var package in dependencies.EnumerateObject())
            {
                var version = package.Value.ValueKind == JsonValueKind.Object
                    ? package.Value.GetProperty("version").GetString()
                    : package.Value.GetString();
                if (version is null || !version.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) continue;
                var local = version[5..];
                if (local.Length == 0 || Path.IsPathRooted(local) || local.Contains(':') || local.Contains('%'))
                    throw new InvalidDataException($"Local Unity package '{package.Name}' must use a relative path inside the pinned project.");

                var target = Path.GetFullPath(local, packages);
                var relative = Path.GetRelativePath(project, target);
                if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                    Path.IsPathRooted(relative) || !Path.Exists(target))
                    throw new InvalidDataException($"Local Unity package '{package.Name}' is missing from the pinned project or points outside it.");
                StreamingArtifactValidator.CheckOrdinaryPath(target);
            }
        }
    }

    public void Publish(string buildOutput, string destination, CancellationToken ct)
    {
        StreamingArtifactValidator.CheckOrdinaryPath(buildOutput);
        ValidateOutputTree(new DirectoryInfo(buildOutput), ct);
        var parent = Directory.GetParent(destination)!.FullName;
        StreamingArtifactValidator.CheckOrdinaryPath(Directory.GetParent(parent)!.FullName);
        Directory.CreateDirectory(parent);
        StreamingArtifactValidator.CheckOrdinaryPath(parent);
        ct.ThrowIfCancellationRequested();
        Directory.Move(buildOutput, destination);
    }

    private static void ValidateOutputTree(DirectoryInfo directory, CancellationToken ct)
    {
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The isolated build produced linked output.");
            if (entry is DirectoryInfo child) ValidateOutputTree(child, ct);
        }
    }

    public void Dispose()
    {
        StreamingArtifactValidator.CheckOrdinaryPath(ProjectPath);
        DeleteOwnedTree(new DirectoryInfo(ProjectPath));
    }

    private static void DeleteOwnedTree(DirectoryInfo directory)
    {
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            var attributes = entry.Attributes;
            if (entry is DirectoryInfo child)
            {
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    child.Delete();
                else
                    DeleteOwnedTree(child);
                continue;
            }

            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.ReadOnly)) == FileAttributes.ReadOnly)
                entry.Attributes = attributes & ~FileAttributes.ReadOnly;
            entry.Delete();
        }
        directory.Delete();
    }
}
