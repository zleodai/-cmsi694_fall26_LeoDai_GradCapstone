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
        // Unity importers and plug-ins can still apply the Win32 path limit.
        // Keep the project outside the workspace hierarchy to leave room for PackageCache.
        var temp = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        StreamingArtifactValidator.CheckOrdinaryPath(temp);
        if (ContainsPath(workspace, temp))
            throw new InvalidOperationException("The Windows temp directory must be outside the pinned Unity workspace.");
        var owned = new PipelineBuildWorkspace(Directory.CreateTempSubdirectory("po-").FullName);
        try
        {
            await CopyTreeAsync(new DirectoryInfo(workspace), owned.ProjectPath, projectRoot: true, ct);
            await ValidateLocalPackagesAsync(owned.ProjectPath, ct);
            return owned;
        }
        catch
        {
            owned.Dispose();
            throw;
        }
    }

    private static async Task CopyTreeAsync(DirectoryInfo source, string destination, bool projectRoot, CancellationToken ct, bool buildOutput = false)
    {
        foreach (var entry in source.EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if (!buildOutput && (SourceControlMetadata.Contains(entry.Name) ||
                (projectRoot && (GeneratedRootDirectories.Contains(entry.Name) ||
                    entry.Extension.ToLowerInvariant() is ".csproj" or ".sln" or ".slnx" or ".user" or ".tmp"))))
                continue;

            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"The Unity build tree includes a linked path: {entry.Name}.");

            var target = Path.Combine(destination, entry.Name);
            if (entry is DirectoryInfo directory)
            {
                Directory.CreateDirectory(target);
                await CopyTreeAsync(directory, target, projectRoot: false, ct, buildOutput);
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
                if (!ContainsPath(project, target) || !Path.Exists(target))
                    throw new InvalidDataException($"Local Unity package '{package.Name}' is missing from the pinned project or points outside it.");
                StreamingArtifactValidator.CheckOrdinaryPath(target);
            }
        }
    }

    private static bool ContainsPath(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    public async Task PublishAsync(string buildOutput, string destination, CancellationToken ct)
    {
        StreamingArtifactValidator.CheckOrdinaryPath(buildOutput);
        var parent = Directory.GetParent(destination)!.FullName;
        var builds = Directory.GetParent(parent)!.FullName;
        StreamingArtifactValidator.CheckOrdinaryPath(Directory.GetParent(builds)!.FullName);
        Directory.CreateDirectory(builds);
        StreamingArtifactValidator.CheckOrdinaryPath(builds);
        Directory.CreateDirectory(parent);
        StreamingArtifactValidator.CheckOrdinaryPath(parent);

        // OS temp may be on another drive. Stage a complete copy on the
        // destination volume before making the registered output path visible.
        var stagingPath = Path.Combine(parent, ".p-" + Guid.NewGuid().ToString("N")[..12]);
        if (Path.Exists(stagingPath)) throw new IOException("The build publication folder already exists.");
        using var staging = new PipelineBuildWorkspace(Directory.CreateDirectory(stagingPath).FullName);
        var candidate = Directory.CreateDirectory(Path.Combine(staging.ProjectPath, "output")).FullName;
        await CopyTreeAsync(new DirectoryInfo(buildOutput), candidate, projectRoot: false, ct, buildOutput: true);
        ct.ThrowIfCancellationRequested();
        Directory.Move(candidate, destination);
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
