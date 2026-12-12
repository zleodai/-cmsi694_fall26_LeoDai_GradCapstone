using System.Diagnostics;
using PlaytestOps.Web.Pipelines;

VerifyRepositorySpecs();
if (args is ["--repository-specs"]) return;
if (args is ["--inspect", var workspace, var repository, var branchName])
{
    // This path only queries the bound branch and checks the current local tree.
    // It cannot switch, undo, check in, or promote anything in the supplied workspace.
    var readBinding = new PipelineBinding("inspection", "inspection", repository, workspace, "", [branchName]);
    var client = new UvcsPipelineSource();
    var canonical = await UvcsPipelineSource.ResolveBinding(readBinding, branchName, CancellationToken.None);
    var head = await client.HeadAsync(canonical, branchName, CancellationToken.None);
    var current = await UvcsPipelineSource.VerifyCurrentWorkspace(canonical, CancellationToken.None);
    Check(current.Revision == head, $"verified pinned tree for {canonical.Repository} {branchName} cs:{head}, " +
        $"{current.Inputs.Count(input => input.ContentHash != null)} files");
    return;
}
if (args is not [var fixtureRoot] || !Path.IsPathFullyQualified(fixtureRoot) || Directory.Exists(fixtureRoot))
    throw new ArgumentException("Pass a new, absolute output directory for this disposable localhost UVCS qualification.");
Directory.CreateDirectory(fixtureRoot);
var repositoryName = "LDAI41SourceQual" + Guid.NewGuid().ToString("N");
var repo = repositoryName + "@localhost:8084";
var runner = Path.Combine(fixtureRoot, "runner");
var author = Path.Combine(fixtureRoot, "author");
string main = "/main", stage = "/main/staging", prod = "/main/prod";
var binding = new PipelineBinding("fixture", "fixture", repo, runner, "", [main, stage, prod]);
var source = new UvcsPipelineSource();
var ct = CancellationToken.None;
Console.WriteLine($"Local repository {repo}, workspaces under {fixtureRoot}");
await Cm(fixtureRoot, "repository", "create", repo);
foreach (var path in new[] { runner, author })
    await Cm(fixtureRoot, "workspace", "create", repositoryName + Path.GetFileName(path), path, repo);

var marker = Path.Combine(author, "marker.txt");
await File.WriteAllTextAsync(marker, "baseline");
await Cm(author, "add", "marker.txt");
var settings = Path.Combine("ProjectSettings", "ProjectSettings.asset");
Directory.CreateDirectory(Path.Combine(author, "ProjectSettings"));
await File.WriteAllTextAsync(Path.Combine(author, settings), "settings");
await Cm(author, "add", settings);
var package = Path.Combine("Build", "SharedPackage", "package.json");
Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(author, package))!);
await File.WriteAllTextAsync(Path.Combine(author, package), """{"name":"com.example.tracked","version":"1.0.0"}""");
await Cm(author, "add", package);
await Cm(author, "ci", "--all", "-c=baseline");
await Cm(author, "branch", "create", stage);
await Cm(author, "branch", "create", prod);
Check(await Head(stage) == 1 && await Head(prod) == 1, "empty child branches inherit the base head");
await File.WriteAllTextAsync(marker, "tested");
await Cm(author, "ci", "--all", "-c=tested");
await File.WriteAllTextAsync(marker, "later");
await Cm(author, "ci", "--all", "-c=later");

await source.PrepareAsync(binding, main, 2, ct);
Check(File.ReadAllText(Path.Combine(runner, "marker.txt")) == "tested", "prepared historical cs:2 after Main advanced");
await Reject(() => source.PrepareAsync(binding, stage, 2, ct), "does not belong");
var pending = Path.Combine(runner, "draft.txt");
await File.WriteAllTextAsync(pending, "keep");
await Reject(() => source.PrepareAsync(binding, main, 3, ct), "pending changes");
Check(File.ReadAllText(pending) == "keep", "private work preserved");
File.Delete(pending);
string localMarker = Path.Combine(runner, "marker.txt");
var originalTime = File.GetLastWriteTimeUtc(localMarker);
await File.WriteAllTextAsync(localMarker, "user edit");
await Reject(() => source.PrepareAsync(binding, main, 3, ct), "pending changes");
Check(File.ReadAllText(localMarker) == "user edit", "tracked edit preserved");
await File.WriteAllTextAsync(localMarker, "tested");
File.SetLastWriteTimeUtc(localMarker, originalTime);
await File.WriteAllTextAsync(localMarker, "forged");
File.SetLastWriteTimeUtc(localMarker, originalTime);
await Reject(() => source.PrepareAsync(binding, main, 3, ct), "pending changes");
Check(File.ReadAllText(localMarker) == "forged", "same-length timestamp-preserving edit survived retry");
await File.WriteAllTextAsync(localMarker, "tested");
File.SetLastWriteTimeUtc(localMarker, originalTime);
var localSettings = Path.Combine(runner, settings);
File.SetLastWriteTimeUtc(localSettings, DateTime.UtcNow.AddMinutes(-20));
var timestampStatus = await Cm(runner, "status", "--changed", "--wrp", "--xml");
Check(timestampStatus.Contains("<Type>CH</Type>") && timestampStatus.Contains("ProjectSettings.asset"),
    "native CH produced solely by touching nested ProjectSettings.asset");
await source.PrepareAsync(binding, main, 2, ct);
Check(File.ReadAllText(localSettings) == "settings", "same-revision prepare accepts verified timestamp-only changes");
var attributes = File.GetAttributes(localSettings);
File.SetAttributes(localSettings, attributes | FileAttributes.ReadOnly);
try { await Reject(() => source.PrepareAsync(binding, main, 2, ct), "permissions"); }
finally { File.SetAttributes(localSettings, attributes); }
File.Delete(localSettings);
await Reject(() => source.PrepareAsync(binding, main, 3, ct), "pending changes");
Check(!File.Exists(localSettings), "workspace preparation preserves pending deletion");
await File.WriteAllTextAsync(localSettings, "settings");
await Cm(runner, "checkout", localSettings);
await Reject(() => source.PrepareAsync(binding, main, 3, ct), "pending changes");
await Cm(runner, "undo", localSettings, "--unchanged");
File.Move(localSettings, localSettings + ".moved");
await Reject(() => source.PrepareAsync(binding, main, 3, ct), "pending changes");
Check(File.Exists(localSettings + ".moved"), "workspace preparation preserves moved tracked file");
File.Move(localSettings + ".moved", localSettings);
File.SetLastWriteTimeUtc(localSettings, DateTime.UtcNow.AddMinutes(-15));
var buildDir = Directory.CreateDirectory(Path.Combine(runner, "Builds", "PlaytestOps", "fixture"));
await File.WriteAllTextAsync(Path.Combine(buildDir.FullName, "output.txt"), "generated");
var oldOutput = Path.Combine(runner, "Build", "old-output.txt");
await File.WriteAllTextAsync(oldOutput, "private output");
var inventory = await source.PrepareAsync(binding, main, 3, ct);
Check(inventory.Any(input => input.RelativePath == "Build/SharedPackage/package.json" && input.ContentHash != null) &&
    !inventory.Any(input => input.RelativePath is "Build/old-output.txt" or "Builds/PlaytestOps/fixture/output.txt"),
    "pinned revision includes tracked Build/ package and omits private build output");

Check(File.ReadAllText(localSettings) == "settings" && File.ReadAllText(localMarker) == "later",
    "pinned switch succeeds after native timestamp-only CH without losing content");

Check(await source.ReconcilePromotionAsync(binding, main, 2, stage, 1, "stage-2", ct) == null && await Head(stage) == 1,
    "read-only recovery reports an absent merge without publishing a revision");
var staged = await Promote(main, 2, stage, 1, "stage-2");
Check(await source.ReconcilePromotionAsync(binding, main, 2, stage, staged, "other-rule", ct) == staged && await Head(stage) == staged,
    "read-only recovery accepts an equivalent merge at the expected target head");
var production = await Promote(stage, staged, prod, 1, "prod-stage");
await source.PrepareAsync(binding, prod, production, ct);
Check(File.ReadAllText(localMarker) == "tested", $"Main cs:2 -> Staging cs:{staged} -> Prod cs:{production} preserves tested content");
Check((await source.ChangesAsync(binding, stage, 1, ct)).SequenceEqual([new PipelineChange(staged, stage)]), "Staging feed excludes Main and Prod");
Check((await source.ChangesAsync(binding, main, 1, ct)).SequenceEqual([new PipelineChange(2, main), new(3, main)]), "Main feed ordered and branch-filtered");
await Reject(() => source.ChangesAsync(binding, "/main/unknown", -1, ct), "outside");
await Reject(() => Promote(main, 3, stage, 1, "stale"), "advanced");
Check(await Promote(main, 2, stage, 1, "stage-2") == staged, "uncertain-result retry reconciles the original merge");
Check(await Promote(main, 2, stage, staged, "other-rule") == staged, "second eligible rule reconciles equivalent merge");
var stagedAgain = await Promote(main, 3, stage, staged, "stage-3");
Check(await Promote(main, 2, stage, 1, "stage-2") == staged, "replay after destination advanced returns original result");
Check(stagedAgain > production, "repeated fast-forward-like promotion works after previous merge commit");

// Stage a shelf, then advance the destination to exercise the native compare-and-apply race.
await File.WriteAllTextAsync(marker, "main conflict");
await Cm(author, "ci", "--all", "-c=main-conflict");
var conflictSource = await Head(main);
var stagedShelf = await Cm(author, "merge", $"cs:{conflictSource}", "--to=br:" + stage, "--merge", "--shelve",
    "--nointeractiveresolution", "--machinereadable", "-c=qualification-race");
var shelf = stagedShelf.Split('\n').Single(x => x.StartsWith("SHELVE ")).Split(' ')[1];
await Cm(author, "switch", "br:" + stage);
await File.WriteAllTextAsync(marker, "independent stage edit");
await Cm(author, "ci", "--all", "-c=independent-stage");
long independent = await Head(stage);
await Reject(() => Cm(author, "merge", shelf, "--to=br:" + stage, "--merge", "--no-dst-changes", "--nointeractiveresolution"), "destination");
await Reject(() => Promote(main, conflictSource, stage, independent, "conflict"), "conflict");
Check(await Head(stage) == independent && File.ReadAllText(marker) == "independent stage edit", "conflict and stale shelf preserved destination");

// A changed-then-restored item keeps a different revision ID even when the merge retains the original identical bytes.
await Cm(author, "switch", "br:" + main);
const string revertStage = "/main/revert-stage";
await Cm(author, "branch", "create", revertStage);
var revertBinding = binding with { Branches = [main, revertStage] };
var baseText = File.ReadAllText(marker);
await Cm(author, "checkout", marker);
await File.WriteAllTextAsync(marker, new string('X', baseText.Length));
await Cm(author, "ci", "--all", "-c=break-prefab");
var broken = await Head(main);
Check(!await UvcsPipelineSource.SameTree(binding, $"cs:{conflictSource}@{repo}", $"cs:{broken}@{repo}", ct),
    "equal-sized files with different bytes are rejected");
await Cm(author, "checkout", marker);
await File.WriteAllTextAsync(marker, baseText);
var addedFile = Path.Combine(author, "added.txt");
await File.WriteAllTextAsync(addedFile, "included");
await Cm(author, "add", addedFile);
await Cm(author, "ci", "--all", "-c=restore-and-add");
var restored = await Head(main);
Check(!await UvcsPipelineSource.SameTree(binding, $"cs:{conflictSource}@{repo}", $"cs:{restored}@{repo}", ct),
    "structural tree difference blocks equality even alongside a reverted file");
var revertResult = await source.PromoteAsync(revertBinding, main, restored, revertStage, conflictSource, "revert-stage", ct);
var nativeDiff = await Cm(author, "diff", $"cs:{restored}", $"cs:{revertResult}", "--format={status} {type} {path}");
Check(nativeDiff.Contains("C F") && nativeDiff.Contains("marker.txt"), "native diff flags restored identical file revisions as changed");
await source.PrepareAsync(revertBinding, revertStage, revertResult, ct);
Check(File.ReadAllText(localMarker) == baseText && File.ReadAllText(Path.Combine(runner, "added.txt")) == "included",
    $"break-and-revert promotion cs:{restored} -> cs:{revertResult} preserves restored bytes and the new file");

Task<long> Head(string branch) => source.HeadAsync(binding, branch, ct);
Task<long> Promote(string from, long number, string to, long expected, string operation) =>
    source.PromoteAsync(binding, from, number, to, expected, operation, ct);

static void Check(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
    Console.WriteLine("PASS " + message);
}

static void VerifyRepositorySpecs()
{
    string[] valid = ["Project@localhost:8084", "Group/Production Game@studio@unity", "Unit/Subgroup/Repo@123@cloud"];
    string[] invalid = ["/Group/Repo@s", "Group//Repo@s", "Group/../Repo@s", "Group/Repo/@s", "Group\\Repo@s",
        "Group/'quoted'@s", "Group/Repo#cs:5@s", "Group/Repo@s\nother", "Group/Repo@s/foreign"];
    Check(valid.All(UvcsPipelineSource.ValidRepository) && invalid.All(spec => !UvcsPipelineSource.ValidRepository(spec)),
        "grouped and legacy repository specs preserve UVCS query boundaries");
    const string name = "Group/Production Game";
    const string row = "Group/Production Game\tstudio@unity\ta2a6b5a4-308d-40ae-80e0-f477f5fdd7b6";
    Check(UvcsPipelineSource.ResolveCloudRepository(name, row) == name + "@studio@unity",
        "native numeric Cloud alias resolves to the exact named repository");
    foreach (string listing in new[] { row.Replace("Group/", "Foreign/"), row + "\n" + row, row.Replace("studio@unity", "other/server"),
        row.Replace("a2a6b5a4-308d-40ae-80e0-f477f5fdd7b6", "unknown") })
    {
        try { UvcsPipelineSource.ResolveCloudRepository(name, listing); }
        catch (InvalidOperationException) { continue; }
        throw new InvalidOperationException("Ambiguous or different Cloud repository identity was accepted.");
    }
    Console.WriteLine("PASS absent, ambiguous and malformed repository attestations rejected");
}

static async Task Reject(Func<Task> operation, string reason)
{
    try { await operation(); }
    catch (InvalidOperationException e) when (e.Message.Contains(reason, StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine("PASS rejected: " + e.Message);
        return;
    }
    throw new InvalidOperationException("Expected rejection: " + reason);
}

static async Task<string> Cm(string root, params string[] args)
{
    var info = new ProcessStartInfo("cm") { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
    foreach (var arg in args) info.ArgumentList.Add(arg);
    using var process = Process.Start(info)!;
    process.StandardInput.Close();
    var error = process.StandardError.ReadToEndAsync();
    var output = await process.StandardOutput.ReadToEndAsync();
    await process.WaitForExitAsync();
    var diagnostic = await error;
    if (process.ExitCode != 0) throw new InvalidOperationException(output + diagnostic);
    return output;
}
