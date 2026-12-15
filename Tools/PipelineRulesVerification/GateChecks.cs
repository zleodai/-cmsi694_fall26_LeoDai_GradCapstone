using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using PlaytestOps.Web.Pipelines;

internal static class GateChecks
{
    public static async Task RunAsync(string scratch, PipelineSettings settings, PipelineBinding binding)
    {
        CheckPlanValidation(binding);
        CheckUnityResults();
        await CheckStyleAsync(scratch, binding);
        await CheckBuildWorkspaceAsync(scratch, binding);
        CheckEvidence(settings);
    }

    private static void CheckPlanValidation(PipelineBinding binding)
    {
        PipelineStep style = new("Style"), build = new("Build"), load = new("Load"), soak = new("Soak");
        PipelineStep promote = new("Promote", binding.Branches[1]);
        var cases = new (string Label, PipelineStep[] Steps, bool Valid)[]
        {
            ("a conventional forward promotion", [style, promote], true),
            ("promotion without a gate", [promote], false),
            ("a gate after promotion", [style, promote, build], false),
            ("promotion to an unbound branch", [style, promote with { Target = "/other" }], false),
            ("a load before a build", [load, build], false),
            ("a soak without a build", [soak], false),
            ("a load ramp beginning at two", [build, load with { Players = [2, 4, 8] }], true),
            ("a load ramp below two", [build, load with { Players = [1, 4] }], false),
            ("an empty load ramp", [build, load with { Players = [] }], false),
            ("a repeated load wave", [build, load with { Players = [4, 4] }], false),
            ("a descending load ramp", [build, load with { Players = [8, 4] }], false),
            ("a five-minute soak with two players", [build, soak with { Players = [2], Minutes = 5 }], true),
            ("a 120-minute soak with four players", [build, soak with { Players = [4], Minutes = 120 }], true),
            ("a four-minute soak", [build, soak with { Minutes = 4 }], false),
            ("a 121-minute soak", [build, soak with { Minutes = 121 }], false),
            ("a soak with five players", [build, soak with { Players = [5] }], false),
            ("an empty plan", [], false),
            ("a 100-step plan", Enumerable.Repeat(style, 100).ToArray(), true),
            ("a 101-step plan", Enumerable.Repeat(style, 101).ToArray(), false)
        };

        foreach (var (label, steps, valid) in cases)
        {
            var input = new PipelineRuleInput("Gate checks", binding.Id, binding.Branches[0], true, steps);
            Require((PipelineSettings.Validate(input, binding) is null) == valid, $"Plan validation handles {label}.");
        }
    }

    private static void CheckUnityResults()
    {
        XDocument Results() => XDocument.Parse("""
            <test-run result="Passed" total="2" passed="2" failed="0" skipped="0" inconclusive="0">
              <test-suite>
                <test-case result="Passed" runstate="Runnable" />
                <test-case result="Passed" runstate="Explicit" />
              </test-suite>
            </test-run>
            """);

        var cases = new (string Label, Action<XElement> Edit, int ExitCode, bool Passed)[]
        {
            ("complete passing results", _ => { }, 0, true),
            ("a Unity process failure despite passing XML", _ => { }, 1, false),
            ("a passing summary with no matching tests", run => run.RemoveNodes(), 0, false),
            ("an incorrect root element", run => run.Name = "test-suite", 0, false),
            ("an incomplete test count", run => run.SetAttributeValue("total", "3"), 0, false),
            ("a missing count", run => run.Attribute("skipped")!.Remove(), 0, false),
            ("a failed summary", run => run.SetAttributeValue("result", "Failed"), 0, false),
            ("a skipped case in a passing summary", run => run.Descendants("test-case").Last().SetAttributeValue("result", "Skipped"), 0, false),
            ("a non-runnable case marked passed", run => run.Descendants("test-case").Last().SetAttributeValue("runstate", "Ignored"), 0, false)
        };

        foreach (var (label, edit, exitCode, passed) in cases)
        {
            var xml = Results();
            edit(xml.Root!);
            Require(UnityPipelineActions.EvaluateTestResults(xml, "EditMode", exitCode).Passed == passed,
                $"Unity result evaluation handles {label}.");
        }
    }

    private static async Task CheckStyleAsync(string scratch, PipelineBinding binding)
    {
        var workspace = Path.Combine(scratch, "style");
        var evidence = Directory.CreateDirectory(Path.Combine(scratch, "style-evidence")).FullName;
        var context = new PipelineActionContext(binding with { Workspace = workspace }, binding.Branches[0], 1,
            Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), null, evidence, []);
        var reportPath = Path.Combine(evidence, "style-report.json");
        Write(workspace, "Assets/Example.cs", "class Example {}\n");
        var noRules = await PipelineStyleCheck.RunAsync(context, CancellationToken.None);
        Require(!noRules.Passed, "Style requires an applicable rule.");
        using (var report = JsonDocument.Parse(File.ReadAllText(reportPath)))
            Require(report.RootElement.GetProperty("filesChecked").GetInt32() == 0, "Style reports zero files when no rules apply.");
        File.Delete(reportPath);

        Write(workspace, ".editorconfig", "root = true\n[*.cs]\ntrim_trailing_whitespace = true\ninsert_final_newline = true\n");
        Write(workspace, "Assets/Example.cs", "class Example { \r\n}\t");
        Write(workspace, "Assets/Nested/.editorconfig", "[*.cs]\ntrim_trailing_whitespace = false\n");
        Write(workspace, "Assets/Nested/Override.cs", "class Override {} \n");
        Write(workspace, "Assets/Plugins/Vendor.cs", "class Vendor {} ");
        Write(workspace, "Assets/Generated.g.cs", "class Generated {} ");
        Write(workspace, "Assets/Tool.cs", "// <auto-generated>\nclass Tool {} ");
        var violations = await PipelineStyleCheck.RunAsync(context, CancellationToken.None);
        Require(!violations.Passed && violations.ReportUrl == PipelineEvidence.Url(context.RunId, context.StepId, "style-report.json"),
            "Style fails and links the violation report.");
        using (var report = JsonDocument.Parse(File.ReadAllText(reportPath)))
        {
            var root = report.RootElement;
            var findings = root.GetProperty("findings").EnumerateArray().Select(f =>
                (f.GetProperty("rule").GetString(), f.GetProperty("file").GetString(), f.GetProperty("line").GetInt32()));
            Require(root.GetProperty("filesChecked").GetInt32() == 2 && root.GetProperty("findingCount").GetInt32() == 3 &&
                findings.SequenceEqual(new (string?, string?, int)[]
                {
                    ("TrailingWhitespace", "Assets/Example.cs", 1),
                    ("TrailingWhitespace", "Assets/Example.cs", 2),
                    ("MissingFinalNewline", "Assets/Example.cs", 2)
                }), "Style honors nested EditorConfig, skips generated and vendor sources, and reports exact lines.");
        }
        File.Delete(reportPath);
        Write(workspace, "Assets/Example.cs", "class Example {}\r\n");
        Require((await PipelineStyleCheck.RunAsync(context, CancellationToken.None)).Passed,
            "Style passes once applicable violations are repaired.");
    }

    private static async Task CheckBuildWorkspaceAsync(string scratch, PipelineBinding binding)
    {
        var source = Path.Combine(scratch, "source");
        Write(source, "Assets/Marker.txt", "pinned");
        Write(source, "Packages/manifest.json", """{"dependencies":{"fixture":"file:../LocalPackage"}}""");
        Write(source, "LocalPackage/package.json", """{"name":"fixture"}""");
        Write(source, "Library/cache", "cache");
        Write(source, "Assets/.git/config", "metadata");
        Write(source, "Assets/Builds/Keep.txt", "authored asset");
        Write(source, "Generated.csproj", "generated project");

        var inputs = new List<PipelineInput>();
        void Track(string path)
        {
            var digest = SHA256.HashData(File.ReadAllBytes(Path.Combine(source, path)));
            inputs.Add(new(path, HashAlgorithmName.SHA256, Convert.ToBase64String(digest)));
        }
        Track("Assets/Marker.txt");
        Track("Packages/manifest.json");
        Track("LocalPackage/package.json");
        Track("Assets/Builds/Keep.txt");
        var context = new PipelineActionContext(binding with { Workspace = source }, "/main", 1, "fixture", "gate", null, scratch, inputs);
        string copy;
        using (var workspace = await PipelineUnityWorkspace.CreateAsync(context, CancellationToken.None))
        {
            copy = workspace.ProjectPath;
            Require(File.ReadAllText(Path.Combine(copy, "Assets/Marker.txt")) == "pinned" &&
                File.Exists(Path.Combine(copy, "LocalPackage/package.json")) &&
                File.Exists(Path.Combine(copy, "Assets/Builds/Keep.txt")),
                "The disposable build includes the pinned content and in-project packages.");
            Require(!Directory.Exists(Path.Combine(copy, "Library")) && !Directory.Exists(Path.Combine(copy, "Assets/.git")) &&
                !File.Exists(Path.Combine(copy, "Generated.csproj")), "The disposable build omits generated files and source control metadata.");
            Write(copy, "Assets/Marker.txt", "modified by Unity");
            var build = Path.Combine(copy, "output");
            Write(build, "Player.exe", "new player");
            var destination = Path.Combine(source, "Builds", "PlaytestOps", "fixture");
            await workspace.PublishAsync(build, destination, CancellationToken.None);
            Write(build, "Player.exe", "replacement");

            try
            {
                await workspace.PublishAsync(build, destination, CancellationToken.None);
                throw new InvalidOperationException("Publishing to an existing destination unexpectedly succeeded.");
            }
            catch (IOException) { }

            Require(File.ReadAllText(Path.Combine(destination, "Player.exe")) == "new player" &&
                Directory.GetDirectories(Path.GetDirectoryName(destination)!).SequenceEqual([destination]),
                "Publication preserves existing output and removes staging directories after a failed replacement.");
        }
        Require(!Directory.Exists(copy) && File.ReadAllText(Path.Combine(source, "Assets/Marker.txt")) == "pinned",
            "Disposal removes the build copy and leaves the pinned workspace unchanged.");

        Write(source, "Packages/packages-lock.json", """{"dependencies":{"fixture":{"version":"file:../Missing"}}}""");
        Track("Packages/packages-lock.json");
        try
        {
            using var invalid = await PipelineUnityWorkspace.CreateAsync(context, CancellationToken.None);
            throw new InvalidOperationException("A missing local package in the lockfile unexpectedly passed.");
        }
        catch (InvalidDataException error) when (error.Message.Contains("'fixture'", StringComparison.Ordinal))
        {
            Require(true, "A missing local package in the lockfile blocks a build.");
        }
    }

    private static void CheckEvidence(PipelineSettings settings)
    {
        var run = Guid.NewGuid().ToString("N");
        var step = Guid.NewGuid().ToString("N");
        var folder = settings.StepDirectory(run, step);
        foreach (var name in new[] { "test-results.xml", "B.JSON", "unity.log", "player.exe", "invalid name.txt", "nested/hidden.txt" })
            Write(folder, name, name);

        Require(PipelineEvidence.Files(settings, run, step).SequenceEqual(["B.JSON", "test-results.xml", "unity.log"]),
            "Evidence lists only supported files directly inside the step folder, in ordinal order.");
        Require(PipelineEvidence.Files(settings, run, Guid.NewGuid().ToString("N")).Count == 0 &&
            PipelineEvidence.Files(settings, run, "../" + step).Count == 0, "Missing or invalid step identifiers have no evidence.");

        const string load = "/Loads?id=fixture";
        Require(PipelineEvidence.LocalReport(load) == load && PipelineEvidence.LocalReport("/Builds/fixture") == "/Builds/fixture" &&
            PipelineEvidence.LocalReport("https://example.test/Loads?id=fixture") is null &&
            PipelineEvidence.LocalReport("/Loads?id=fixture\n") is null,
            "Report references keep supported local URLs and discard external or malformed ones.");
    }

    private static void Write(string root, string relative, string content)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }
}
