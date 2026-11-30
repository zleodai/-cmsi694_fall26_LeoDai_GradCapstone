using System.Security.Cryptography;
using System.Text.Json;
using PlaytestOps.Web.Streaming;

namespace PlaytestOps.Web.Pipelines;

// Imports, tests and build processors may write to the open project.
internal sealed class PipelineUnityWorkspace : IDisposable
{
    private PipelineUnityWorkspace(string path) => ProjectPath = path;

    public string ProjectPath { get; }

    public static async Task<PipelineUnityWorkspace> CreateAsync(PipelineActionContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string workspace = context.Binding.Workspace;
        StreamingArtifactValidator.CheckOrdinaryPath(workspace);
        // Unity importers and plug-ins can still apply the Win32 path limit.
        // Keep the project outside the workspace hierarchy to leave room for PackageCache.
        var temp = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        StreamingArtifactValidator.CheckOrdinaryPath(temp);
        if (ContainsPath(workspace, temp))
            throw new InvalidOperationException("The Windows temp directory must be outside the pinned Unity workspace.");
        var owned = new PipelineUnityWorkspace(Directory.CreateTempSubdirectory("po-").FullName);
        try
        {
            foreach (var entry in context.Inputs)
            {
                ct.ThrowIfCancellationRequested();
                await CopyInputAsync(workspace, owned.ProjectPath, entry, ct);
            }
            await ValidateLocalPackagesAsync(owned.ProjectPath, ct);
            return owned;
        }
        catch
        {
            owned.Dispose();
            throw;
        }
    }

    private static async Task CopyInputAsync(string workspace, string destination, PipelineInput entry, CancellationToken ct)
    {
        var source = Path.GetFullPath(entry.RelativePath, workspace);
        var target = Path.GetFullPath(entry.RelativePath, destination);
        if (!ContainsPath(workspace, source) || !ContainsPath(destination, target))
            throw new InvalidDataException($"Pinned input falls outside the Unity project: {entry.RelativePath}.");
        StreamingArtifactValidator.CheckOrdinaryPath(source);
        if (entry.ContentHash is null)
        {
            if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);
            Directory.CreateDirectory(target);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            128 * 1024, FileOptions.Asynchronous);
        await input.CopyToAsync(output, ct);
        // Check the actual copy in case an external tool edited the source after PrepareAsync.
        output.Position = 0;
        var hash = await CryptographicOperations.HashDataAsync(entry.HashAlgorithm, output, ct);
        if (Convert.ToBase64String(hash) != entry.ContentHash)
            throw new InvalidDataException($"Copied input differs from the pinned UVCS revision: {entry.RelativePath}.");
    }

    private static async Task CopyBuildOutputAsync(DirectoryInfo source, string destination, CancellationToken ct)
    {
        foreach (var entry in source.EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"The Unity build tree includes a linked path: {entry.Name}.");

            var target = Path.Combine(destination, entry.Name);
            if (entry is DirectoryInfo directory)
            {
                Directory.CreateDirectory(target);
                await CopyBuildOutputAsync(directory, target, ct);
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
        using var staging = new PipelineUnityWorkspace(Directory.CreateDirectory(stagingPath).FullName);
        var candidate = Directory.CreateDirectory(Path.Combine(staging.ProjectPath, "output")).FullName;
        await CopyBuildOutputAsync(new DirectoryInfo(buildOutput), candidate, ct);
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
