using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace PlaytestOps.Web.Pipelines;

public sealed class UvcsPipelineSource : IPipelineSource
{
    private static readonly string Client = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "PlasticSCM5", "client", "cm.exe");

    public async Task<long> HeadAsync(PipelineBinding binding, string branch, CancellationToken ct)
    {
        binding = await ResolveBinding(binding, branch, ct);
        var branches = await Find(binding, "branch", $"where name='{branch.Split('/')[^1]}'", ct);
        var row = branches.Elements("BRANCH").SingleOrDefault(x => Field(x, "NAME") == branch);
        if (row is null) throw Error($"UVCS branch {branch} does not exist in {binding.Repository}.");
        CheckRepository(binding, row);
        // An empty child branch reports its inherited parent revision here.
        return Number(row, "CHANGESET");
    }

    public async Task<IReadOnlyList<PipelineChange>> ChangesAsync(PipelineBinding binding, string branch, long after, CancellationToken ct)
    {
        binding = await ResolveBinding(binding, branch, ct);
        if (after < -1) throw Error("Invalid UVCS changeset cursor.");
        var rows = await Find(binding, "changeset", FormattableString.Invariant(
            $"where branch='br:{branch}' and changesetid > {after} order by changesetid asc limit 100"), ct);
        var changes = new List<PipelineChange>();
        foreach (var row in rows.Elements())
        {
            var revision = ReadChange(binding, branch, row);
            if (revision <= after) throw Error("UVCS returned an unordered changeset page.");
            changes.Add(new(revision, branch));
            after = revision;
        }
        return changes;
    }

    public async Task<IReadOnlyList<PipelineInput>> PrepareAsync(PipelineBinding binding, string branch, long revision, CancellationToken ct)
    {
        binding = await ResolveBinding(binding, branch, ct);
        await RequireRevision(binding, branch, revision, ct);
        var loaded = await VerifyCurrentWorkspace(binding, ct);
        if (loaded.Revision == revision) return loaded.Inputs;
        // cm refuses an ordinary pinned switch while even timestamp-only CH rows remain.
        // Its unchanged filter rechecks content, and is restricted to individually verified tracked files.
        foreach (var path in loaded.Touched.Keys)
            await Cm(binding, ct, "undo", Path.Combine(binding.Workspace, path), "--unchanged", "--machinereadable");
        if (loaded.Touched.Count != 0)
        {
            var clean = await InspectWorkspace(binding, ct);
            if (clean.Revision != loaded.Revision || clean.Touched.Count != 0)
                throw Error("UVCS workspace has pending changes after timestamp verification.");
        }
        await Cm(binding, ct, "update", $"--changeset=cs:{revision}", "--dontmerge");
        var prepared = await InspectWorkspace(binding, ct);
        if (prepared.Revision != revision)
            throw Error($"UVCS workspace failed to load {branch} cs:{revision}.");
        return await VerifyFiles(binding, revision, prepared.Touched, ct);
    }

    private static string PromotionMarker(PipelineBinding binding, string sourceBranch, long sourceRevision,
        string targetBranch, long expectedTarget, string operationId)
        => "PlaytestOps promotion " + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{operationId}\n{binding.Repository}\n{sourceBranch}\n{sourceRevision}\n{targetBranch}\n{expectedTarget}")));

    public async Task<long?> ReconcilePromotionAsync(PipelineBinding binding, string sourceBranch, long sourceRevision,
        string targetBranch, long expectedTarget, string operationId, CancellationToken ct)
    {
        binding = await ResolveBinding(binding, targetBranch, ct);
        if (Array.IndexOf(binding.Branches, targetBranch) <= Array.IndexOf(binding.Branches, sourceBranch) || expectedTarget < 0 || string.IsNullOrWhiteSpace(operationId))
            throw Error("Invalid UVCS promotion source, destination or operation ID.");
        await RequireRevision(binding, sourceBranch, sourceRevision, ct);
        var marker = PromotionMarker(binding, sourceBranch, sourceRevision, targetBranch, expectedTarget, operationId);
        string source = $"cs:{sourceRevision}@{binding.Repository}";
        var merges = await Find(binding, "merge", $"where srcchangeset={sourceRevision} and dstbranch='br:{targetBranch}'", ct);
        foreach (var row in merges.Elements("MERGE"))
        {
            if (Field(row, "TYPE") != "merge" || Field(row, "SRCBRANCH") != "br:" + sourceBranch ||
                Field(row, "DSTBRANCH") != "br:" + targetBranch || Number(row, "SRCCHANGESET") != sourceRevision)
                continue;
            var result = Number(row, "DSTCHANGESET");
            bool sameOperation = Field(row, "DSTCOMMENT") == marker;
            if (!sameOperation && result != await HeadAsync(binding, targetBranch, ct)) continue;
            if (await SameTree(binding, source, $"cs:{result}@{binding.Repository}", ct)) return result;
        }
        return null;
    }

    public async Task<long> PromoteAsync(PipelineBinding binding, string sourceBranch, long sourceRevision,
        string targetBranch, long expectedTarget, string operationId, CancellationToken ct)
    {
        binding = await ResolveBinding(binding, targetBranch, ct);
        Task<long?> Reconcile() => ReconcilePromotionAsync(binding, sourceBranch, sourceRevision, targetBranch, expectedTarget, operationId, ct);
        if (await Reconcile() is long existing) return existing;
        long actualTarget = await HeadAsync(binding, targetBranch, ct);
        if (actualTarget != expectedTarget) throw Stale(targetBranch, expectedTarget, actualTarget);

        var marker = PromotionMarker(binding, sourceBranch, sourceRevision, targetBranch, expectedTarget, operationId);
        string source = $"cs:{sourceRevision}@{binding.Repository}";
        string destination = $"--to=br:{targetBranch}@{binding.Repository}";
        var preview = await Cm(binding, ct, "merge", source, destination, "--machinereadable", "--printcontributors");
        if (Regex.IsMatch(preview, @"(?m)^\S*CONFLICT\b"))
            throw Error($"UVCS merge conflict promoting {sourceBranch} cs:{sourceRevision} to {targetBranch}. No revision was published.");
        long dest = Contributor(preview, "DST");
        if (dest != expectedTarget) throw Stale(targetBranch, expectedTarget, dest);
        long ancestor = Contributor(preview, "BASE");
        if (ancestor != dest && !await SameTree(binding, $"cs:{ancestor}@{binding.Repository}", $"cs:{dest}@{binding.Repository}", ct))
            throw Error($"UVCS destination {targetBranch} cs:{dest} has independent changes since cs:{ancestor}. Resolve the divergence before promotion.");

        // A merge shelf fixes both contributors. UVCS atomically refuses to apply it if its parent stops being head.
        var shelves = await Find(binding, "shelve", $"where comment='{marker}' and parent={expectedTarget}", ct);
        string shelf;
        if (shelves.Elements("SHELVE").FirstOrDefault() is { } previous)
        {
            shelf = $"sh:{Number(previous, "SHELVEID")}@{binding.Repository}";
        }
        else
        {
            var output = await Cm(binding, ct, "merge", source, destination, "--merge", "--shelve",
                "--nointeractiveresolution", "--machinereadable", "-c=" + marker);
            var match = Regex.Match(output, @"(?m)^SHELVE sh:(\d+)@");
            if (!match.Success) throw Error($"UVCS could not stage a conflict-free promotion to {targetBranch}.");
            var metadata = (await Find(binding, "shelve", $"where shelveid={match.Groups[1].Value}", ct)).Elements("SHELVE").Single();
            if (Number(metadata, "PARENT") != expectedTarget) throw Stale(targetBranch, expectedTarget, Number(metadata, "PARENT"));
            shelf = $"sh:{Number(metadata, "SHELVEID")}@{binding.Repository}";
        }
        if (!await SameTree(binding, source, shelf, ct))
            throw Error($"UVCS merge result differs from tested cs:{sourceRevision}. No revision was published.");
        try
        {
            await Cm(binding, ct, "merge", shelf, destination, "--merge", "--no-dst-changes", "--nointeractiveresolution",
                "--machinereadable", "-c=" + marker);
        }
        catch (InvalidOperationException)
        {
            if (await Reconcile() is long committed) return committed;
            actualTarget = await HeadAsync(binding, targetBranch, ct);
            if (actualTarget != expectedTarget) throw Stale(targetBranch, expectedTarget, actualTarget);
            throw;
        }
        return await Reconcile() ?? throw Error($"UVCS did not confirm a merge link from cs:{sourceRevision} to {targetBranch}.");
    }

    private static InvalidOperationException Stale(string branch, long expected, long actual) =>
        Error($"UVCS destination {branch} advanced from expected cs:{expected} to cs:{actual}. Rerun gates against the new destination.");

    private static long Contributor(string preview, string role)
    {
        var match = Regex.Match(preview, $@"(?m)^CONTRIBUTOR {role} (\d+) ");
        return match.Success ? Parse(match.Groups[1].Value) : throw Error("UVCS could not establish merge ancestry. " + preview.Trim()[..Math.Min(240, preview.Trim().Length)]);
    }

    internal static async Task<bool> SameTree(PipelineBinding b, string left, string right, CancellationToken ct)
    {
        var diff = await Cm(b, ct, "diff", left, right, "--repositorypaths", "--comparisonmethod=recognizeall",
            "--format={status}\t{type}\t{path}\t{baserevid}\t{revid}\t{fsprotection}");
        foreach (var line in diff.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            // Native diff can flag a reverted file solely because its revision IDs differ.
            var fields = line.TrimEnd('\r').Split('\t');
            if (fields is not ["C", "F" or "B", var quoted, var from, var to, "\"\""] ||
                quoted.Length < 4 || !quoted.StartsWith("\"/") || !quoted.EndsWith('"')) return false;
            string path = quoted[1..^1];
            if (path.IndexOfAny(['#', '@', ';', '"', '\\']) >= 0 || path.Any(char.IsControl)) return false;
            var revisions = (await Find(b, "revision", $"where id={Parse(from)} or id={Parse(to)}", ct)).Elements().ToArray();
            var expectedType = fields[1] == "F" ? "txt" : "bin";
            if (revisions.Length != 2 || revisions.Any(r => r.Name != "REVISION" || Field(r, "TYPE") != expectedType) ||
                !revisions.Select(r => Number(r, "ID")).ToHashSet().SetEquals([Parse(from), Parse(to)]) ||
                revisions.Select(r => Number(r, "ITEMID")).Distinct().Count() != 1 ||
                revisions.Select(r => Number(r, "SIZE")).Distinct().Count() != 1) return false;
            foreach (var revision in revisions) CheckRepository(b, revision);
            var leftProtection = await ReadProtection(b, path, left, from, ct);
            if (leftProtection is null || leftProtection != await ReadProtection(b, path, right, to, ct)) return false;
            var leftHash = await HashFile(b, path, left, ct);
            var rightHash = await HashFile(b, path, right, ct);
            if (!leftHash.SequenceEqual(rightHash)) return false;
        }
        return true;
    }

    private static async Task<string?> ReadProtection(PipelineBinding b, string path, string spec, string revision, CancellationToken ct)
    {
        int slash = path.LastIndexOf('/');
        string directory = slash == 0 ? "/" : path[..slash];
        var listing = await Cm(b, ct, "cat", $"serverpath:{directory}#{spec}", "--debug");
        // Directory debug entries carry revision ID, exact basename (which may include spaces), and protection.
        var pattern = $@"(?m)^{revision} {Regex.Escape(path[(slash + 1)..])} (-?\d+)\r?$";
        var matches = Regex.Matches(listing, pattern);
        return matches.Count == 1 ? matches[0].Groups[1].Value : null;
    }

    private static async Task<byte[]> HashFile(PipelineBinding b, string path, string spec, CancellationToken ct)
    {
        // Use the raw file export for binary data as well as text. Standard-output decoding may alter bytes.
        var temp = Path.GetTempFileName();
        try
        {
            await Cm(b, ct, "cat", $"serverpath:{path}#{spec}", "--raw", "--file=" + temp);
            await using var file = File.OpenRead(temp);
            return await SHA256.HashDataAsync(file, ct);
        }
        finally { File.Delete(temp); }
    }

    private static async Task RequireRevision(PipelineBinding b, string branch, long revision, CancellationToken ct)
    {
        Validate(b, branch);
        if (revision < 0) throw Error("Invalid UVCS revision.");
        var rows = await Find(b, "changeset", $"where branch='br:{branch}' and changesetid={revision}", ct);
        if (rows.Elements().SingleOrDefault() is not { } row || ReadChange(b, branch, row) != revision)
            throw Error($"UVCS cs:{revision} does not belong to {branch} in {b.Repository}.");
    }

    private static long ReadChange(PipelineBinding b, string branch, XElement row)
    {
        CheckRepository(b, row);
        if (row.Name != "CHANGESET" || Field(row, "BRANCH") != branch)
            throw Error("UVCS changeset returned outside the requested branch.");
        return Number(row, "CHANGESETID");
    }

    private static void CheckRepository(PipelineBinding b, XElement row)
    {
        if (Field(row, "REPNAME") + "@" + Field(row, "REPSERVER") != b.Repository)
            throw Error("UVCS response repository differs from the configured repository.");
    }

    internal static async Task<(long Revision, Dictionary<string, string> Touched, IReadOnlyList<PipelineInput> Inputs)>
        VerifyCurrentWorkspace(PipelineBinding binding, CancellationToken ct)
    {
        var loaded = await InspectWorkspace(binding, ct);
        var inputs = await VerifyFiles(binding, loaded.Revision, loaded.Touched, ct);
        return (loaded.Revision, loaded.Touched, inputs);
    }

    private static async Task<(long Revision, Dictionary<string, string> Touched)> InspectWorkspace(PipelineBinding b, CancellationToken ct)
    {
        var identity = (await Cm(b, ct, "gwp", b.Workspace, "--extended", "--format={wkpath}{tab}{type}{tab}{dynamic}"))
            .TrimEnd('\r', '\n').Split('\t');
        if (identity is not [var root, "regular", "static"] || !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(b.Workspace)), StringComparison.OrdinalIgnoreCase))
            throw Error("UVCS binding must point to the root of a regular static workspace.");
        var xml = Xml(await Cm(b, ct, "status", "--all", "--hiddenchanged", "--cloaked", "--ignored", "--cutignored",
            "--wrp", "--xml", "--encoding=utf-8"), "StatusOutput");
        if (xml.Elements().Any(x => x.Name.LocalName is not ("WorkspaceStatus" or "WkConfigType" or "WkConfigName" or "Changes")) ||
            xml.Element("Changes")?.Elements().Any(x => x.Name != "Change") == true)
            throw Error("UVCS workspace contains pending merge state or unsupported changes.");
        var status = xml.Element("WorkspaceStatus")?.Elements().SingleOrDefault();
        var repo = status?.Element("RepSpec");
        if (status?.Name != "Status" || repo is null || Field(repo, "Name") + "@" + Field(repo, "Server") != b.Repository)
            throw Error("UVCS workspace repository differs from the binding.");
        var touched = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var change in xml.Descendants("Change"))
        {
            var path = Field(change, "Path").Replace('\\', '/');
            var type = Field(change, "Type");
            if (string.IsNullOrEmpty((string?)change.Element("MergesInfo")))
            {
                if (type is "PR" or "IG" && Generated(path)) continue;
                if (type == "CH" && change.Element("MergesInfo")?.Value == "" && change.Element("OldPath")?.Value == "" &&
                    change.Element("PrintableMovedPath")?.Value == "" && path.IndexOfAny(['#', '@', ';']) < 0 &&
                    Field(change, "RevisionType") is "enTextFile" or "enBinaryFile" &&
                    touched.TryAdd(path, Field(change, "RevisionType"))) continue;
            }
            throw Error($"UVCS workspace has pending changes at {path}. Preserve or move them before retrying.");
        }
        return (Number(status, "Changeset"), touched);
    }

    // LDAI-41's repository-tree check catches partial updates and edits hidden by timestamp-based status.
    private static async Task<IReadOnlyList<PipelineInput>> VerifyFiles(PipelineBinding b, long revision, IReadOnlyDictionary<string, string> touched, CancellationToken ct)
    {
        const string format = "--format={wkpath}\t{type}\t{repspec}\t{symlinktarget}\t{hashalgorithm}\t{hash}\t{chmod}\t{revid}";
        var tree = await Cm(b, ct, "ls", "/", "-R", "--symlink", $"--tree=cs:{revision}@{b.Repository}", format);
        int verifiedTouches = 0;
        var inputs = new List<PipelineInput>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in tree.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            ct.ThrowIfCancellationRequested();
            var fields = line.TrimEnd('\r').Split('\t');
            if (fields.Length != 8 || !fields[0].StartsWith('/') || !seen.Add(fields[0]) ||
                fields[2] != "rep:" + b.Repository || fields[3].Length != 0 ||
                fields[1] is not ("dir" or "txt" or "bin" or "file"))
                throw Error($"Unsupported UVCS tree entry at cs:{revision}.");
            if (fields[0] == "/") continue;
            string[] parts = fields[0][1..].Split('/');
            if (parts.Any(part => part is "" or "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.Equals(".plastic", StringComparison.OrdinalIgnoreCase)))
                throw Error($"Unsupported UVCS path at cs:{revision}.");
            string path = b.Workspace;
            foreach (var part in parts)
            {
                path = Path.Combine(path, part);
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    throw Error($"UVCS workspace contains a reparse point at {fields[0]}.");
            }
            bool inspectTouch = touched.TryGetValue(fields[0][1..], out var statusType);
            if (fields[1] == "dir")
            {
                if (!Directory.Exists(path)) throw Error($"Missing UVCS directory {fields[0]}.");
                inputs.Add(new(fields[0][1..]));
                continue;
            }
            var algorithm = fields[4].ToUpperInvariant() switch
            {
                "MD5" => HashAlgorithmName.MD5, "SHA1" => HashAlgorithmName.SHA1, "SHA256" => HashAlgorithmName.SHA256,
                _ => throw Error("UVCS returned an unsupported file hash.")
            };
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (Convert.ToBase64String(await CryptographicOperations.HashDataAsync(algorithm, file, ct)) != fields[5])
                throw Error($"UVCS workspace has pending changes at {fields[0]} (hash differs from cs:{revision}).");
            inputs.Add(new(fields[0][1..], algorithm, fields[5]));
            if (!inspectTouch) continue;

            // Windows UVCS does not expose a local POSIX mode. Only accept ordinary files without a pinned POSIX mode.
            string requiredType = statusType == "enTextFile" ? "txt" : "bin";
            string workspaceEntry = (await Cm(b, ct, "ls", path, "--symlink", format)).TrimEnd('\r', '\n').Replace('\\', '/');
            if (fields[1] != requiredType || fields[6] != "NOT_DEFINED" || workspaceEntry != line.TrimEnd('\r')[1..] ||
                (File.GetAttributes(path) & ~(FileAttributes.Normal | FileAttributes.Archive)) != 0)
                throw Error($"UVCS workspace has pending changes at {fields[0]} (type, identity or permissions differ).");
            file.Position = 0;
            var localHash = await SHA256.HashDataAsync(file, ct);
            var pinnedHash = await HashFile(b, fields[0], $"cs:{revision}@{b.Repository}", ct);
            if (!localHash.SequenceEqual(pinnedHash))
                throw Error($"UVCS workspace has pending changes at {fields[0]} (raw bytes differ).");
            verifiedTouches++;
        }
        if (verifiedTouches != touched.Count) throw Error("UVCS workspace has pending changes outside the pinned file tree.");
        if (!seen.Contains("/")) throw Error($"UVCS returned an incomplete tree for cs:{revision}.");
        return inputs;
    }
    private static bool Generated(string path)
    {
        string[] directories = ["Library", "Temp", "Logs", "Build", "Builds", "UserSettings", "obj", ".vs", ".idea"];
        return directories.Contains(path.Split('/')[0], StringComparer.OrdinalIgnoreCase) ||
            (!path.Contains('/') && Path.GetExtension(path).ToLowerInvariant() is ".csproj" or ".sln" or ".slnx");
    }

    internal static bool ValidRepository(string spec)
    {
        // UVCS Cloud repositories can live in named groups. Validate each component before
        // interpolating the spec into a cm find expression or a revision selector.
        const string component = @"[a-zA-Z0-9_](?:[a-zA-Z0-9_. -]*[a-zA-Z0-9_-])?";
        return spec.Length <= 1024 && Regex.IsMatch(spec, $@"\A{component}(?:/{component})*@[a-zA-Z0-9][a-zA-Z0-9.:@-]*\z",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    }

    internal static async Task<PipelineBinding> ResolveBinding(PipelineBinding binding, string branch, CancellationToken ct)
    {
        Validate(binding, branch);
        int separator = binding.Repository.IndexOf('@');
        string server = binding.Repository[(separator + 1)..];
        if (!Regex.IsMatch(server, @"\A[0-9]+@cloud\z", RegexOptions.CultureInvariant)) return binding;
        string name = binding.Repository[..separator];
        // A numeric Cloud selector and its named @unity server are aliases. Resolve on the
        // explicitly configured endpoint, then keep exact repo/server comparisons everywhere.
        var aliases = await Cm(binding, ct, "repository", "list", server, "--format={repname}{tab}{repserver}{tab}{repguid}");
        return binding with { Repository = ResolveCloudRepository(name, aliases) };
    }

    internal static string ResolveCloudRepository(string name, string listings)
    {
        var rows = listings.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd('\r').Split('\t'))
            .Where(fields => fields[0] == name).ToArray();
        if (rows is not [[_, var server, var guid]] || !Guid.TryParseExact(guid, "D", out var id) || id == Guid.Empty ||
            !Regex.IsMatch(server, @"\A[a-zA-Z0-9][a-zA-Z0-9.-]*@(?:unity|cloud)\z", RegexOptions.CultureInvariant) ||
            !ValidRepository(name + "@" + server))
            throw Error("UVCS could not resolve a unique Cloud repository identity on the configured server.");
        return name + "@" + server;
    }

    private static void Validate(PipelineBinding b, string branch)
    {
        if (!ValidRepository(b.Repository) ||
            !Path.IsPathFullyQualified(b.Workspace) || !Directory.Exists(b.Workspace))
            throw Error("Invalid UVCS repository or workspace configuration.");
        for (DirectoryInfo? d = new(b.Workspace); d is not null; d = d.Parent)
            if (d.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw Error("UVCS workspace path traverses a reparse point.");
        if (!b.Branches.Contains(branch, StringComparer.Ordinal) || !Regex.IsMatch(branch, @"\A(/[a-zA-Z0-9_. -]+)+\z"))
            throw Error($"UVCS branch {branch} is outside the binding.");
    }

    private static async Task<XElement> Find(PipelineBinding b, string type, string clause, CancellationToken ct) =>
        Xml(await Cm(b, ct, "find", type, $"{clause} on repository '{b.Repository}'", "--xml", "--encoding=utf-8"), "PLASTICQUERY");

    private static XElement Xml(string raw, string root)
    {
        using var reader = XmlReader.Create(new StringReader(raw), new XmlReaderSettings
            { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 8 * 1024 * 1024 });
        var xml = XElement.Load(reader);
        return xml.Name == root ? xml : throw Error("Unexpected UVCS XML root.");
    }

    private static string Field(XElement row, string field) =>
        row.Element(field)?.Value ?? throw Error($"UVCS response missing {field}.");
    private static long Number(XElement row, string field) => Parse(Field(row, field));
    private static long Parse(string value) => long.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
    private static InvalidOperationException Error(string message) => new(message);

    private static async Task<string> Cm(PipelineBinding b, CancellationToken ct, params string[] args)
    {
        ct.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(Client) { WorkingDirectory = b.Workspace, CreateNoWindow = true,
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        using var process = Process.Start(info) ?? throw Error("Failed to start cm.");
        process.StandardInput.Close();
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var error = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            var diagnostic = (await error).Trim();
            var response = await output;
            if (process.ExitCode != 0 || diagnostic.Length > 0)
            {
                if (diagnostic.Length == 0) diagnostic = response.Trim();
                throw Error($"cm {args[0]} failed ({process.ExitCode}): {diagnostic[..Math.Min(diagnostic.Length, 800)]}");
            }
            return response;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw Error($"cm {args[0]} timed out."); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }
}
