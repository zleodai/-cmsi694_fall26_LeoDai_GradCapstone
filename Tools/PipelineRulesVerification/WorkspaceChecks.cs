using System.Security.Cryptography;
using PlaytestOps.Web.Pipelines;

internal static class WorkspaceChecks
{
    private const string Settings = "ProjectSettings/ProjectSettings.asset";
    private const string Package = "Build/SharedPackage/package.json";
    private const string Output = "Build/old-output.txt";

    public static async Task RunAsync(string scratch)
    {
        var project = Directory.CreateDirectory(Path.Combine(scratch, "project")).FullName;
        var inputs = new List<PipelineInput>();
        void Track(string path, string value)
        {
            var file = Path.Combine(project, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, value);
            inputs.Add(new(path, HashAlgorithmName.SHA256, Convert.ToBase64String(SHA256.HashData(File.ReadAllBytes(file)))));
        }
        Track("ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 6000.6.0f1");
        Track(Settings, "original");
        Track(Package, """{"name":"com.example.tracked","version":"1.0.0"}""");
        Track("Packages/manifest.json", """{"dependencies":{"com.example.tracked":"file:../Build/SharedPackage"}}""");
        File.WriteAllText(Path.Combine(project, Output), "previous build");
        var fixtureExe = Path.ChangeExtension(typeof(WorkspaceChecks).Assembly.Location, ".exe");
        var binding = new PipelineBinding("fixture", "test", "fixture@local", project, fixtureExe, ["/main"]);
        var context = new PipelineActionContext(binding, "/main", 1, "fixture", "gate", null, scratch, inputs);
        await CheckReleaseTools(context);

        foreach (var (mode, filter) in new[] { ("EditMode", "Pass"), ("PlayMode", "Fail") })
        {
            var evidence = Directory.CreateDirectory(Path.Combine(scratch, mode)).FullName;
            var step = new PipelineStep(mode, Filter: filter);
            var result = await UnityPipelineActions.RunTestsAsync(step, context with { EvidenceDirectory = evidence }, CancellationToken.None);
            var log = Path.Combine(evidence, "unity-test.log");
            var copy = File.ReadAllText(log);
            if (result.Passed != (filter == "Pass") || result.ReportUrl == null || !File.Exists(Path.Combine(evidence, "test-results.xml")) ||
                !Path.IsPathFullyQualified(copy) || Directory.Exists(copy) || File.ReadAllText(Path.Combine(project, Settings)) != "original")
                throw new InvalidOperationException($"{mode} fixture failed workspace isolation, evidence retention or cleanup: {result.Message}");
            Console.WriteLine($"PASS {mode} {filter} preserves pinned settings and external evidence, releases private copy.");
        }

        // A file changed after UVCS verification must fail before the Editor process starts.
        File.WriteAllText(Path.Combine(project, Settings), "replaced");
        await ExpectRejected("differs from the pinned UVCS revision");
        File.WriteAllText(Path.Combine(project, Settings), "original");

        const string manifest = "Packages/manifest.json";
        inputs.RemoveAll(i => i.RelativePath == manifest);
        Track(manifest, """{"dependencies":{"com.example.tracked":"file:../../outside"}}""");
        await ExpectRejected("points outside");
        inputs.RemoveAll(i => i.RelativePath == manifest);
        Track(manifest, """{"dependencies":{"com.example.tracked":"file:../Build/old-output.txt"}}""");
        await ExpectRejected("missing from the pinned project");

        async Task ExpectRejected(string reason)
        {
            try { using var unexpected = await PipelineUnityWorkspace.CreateAsync(context, CancellationToken.None); }
            catch (InvalidDataException e) when (e.Message.Contains(reason, StringComparison.Ordinal))
            {
                Console.WriteLine("PASS rejected workspace input: " + e.Message);
                return;
            }
            throw new InvalidOperationException("Expected workspace preparation to reject: " + reason);
        }
    }

    private static async Task CheckReleaseTools(PipelineActionContext context)
    {
        using var copy = await PipelineUnityWorkspace.CreateAsync(context, CancellationToken.None);
        await PipelineReleaseTools.InstallSceneChecksAsync(copy, CancellationToken.None);
        var tests = Path.Combine(copy.ProjectPath, "Assets", "PlaytestOpsRunnerChecks");
        if (!File.Exists(Path.Combine(tests, "PlayerBuildScenes.cs")) ||
            !File.Exists(Path.Combine(tests, "PlaytestOps.ReleaseChecks.asmdef")))
            throw new InvalidOperationException("The runner is missing the source or assembly definition for its release tests.");
        await PipelineReleaseTools.EnsureBuildDriverAsync(copy, CancellationToken.None);
        var package = Path.Combine(copy.ProjectPath, "Packages", "com.playtestops.editor");
        var driver = Path.Combine(package, "Editor", "BuildAutomation", "WindowsBuildExecution.cs");
        if (!File.Exists(driver) || !File.Exists(driver + ".meta") || !File.Exists(Path.Combine(package, "package.json")) ||
            Directory.Exists(Path.Combine(context.Binding.Workspace, "Packages", "com.playtestops.editor")))
            throw new InvalidOperationException("The pipeline build driver or its Unity metadata was not isolated correctly.");

        using var specified = await PipelineUnityWorkspace.CreateAsync(context, CancellationToken.None);
        File.WriteAllText(Path.Combine(specified.ProjectPath, "Packages", "packages-lock.json"),
            """{"dependencies":{"com.playtestops.editor":{"version":"0.5.1","depth":1}}}""");
        await PipelineReleaseTools.EnsureBuildDriverAsync(specified, CancellationToken.None);
        if (Directory.Exists(Path.Combine(specified.ProjectPath, "Packages", "com.playtestops.editor")))
            throw new InvalidOperationException("The runner replaced a project-selected build driver.");
        Console.WriteLine("PASS release checks and editor-only build driver ship intact and respect the project's selected package.");
    }

    // Invoked as a child process through the same Windows job and Unity argument path as a real test gate.
    public static int RunEditorFixture(string[] args)
    {
        string Argument(string key) => args[Array.IndexOf(args, key) + 1];
        var project = Argument("-projectPath");
        if (Path.GetFullPath(project) != Environment.CurrentDirectory ||
            File.ReadAllText(Path.Combine(project, Settings)) != "original" || !File.Exists(Path.Combine(project, Package)) ||
            File.Exists(Path.Combine(project, Output)))
            throw new InvalidOperationException("The Editor received the wrong project inputs.");
        File.WriteAllText(Path.Combine(project, Settings), "saved by " + Argument("-testPlatform"));
        File.WriteAllText(Argument("-logFile"), project);
        var pass = Argument("-testFilter") == "Pass";
        var verdict = pass ? "Passed" : "Failed";
        File.WriteAllText(Argument("-testResults"),
            $"""<test-run result="{verdict}" total="1" passed="{(pass ? 1 : 0)}" failed="{(pass ? 0 : 1)}" skipped="0" inconclusive="0"><test-case result="{verdict}"/></test-run>""");
        return pass ? 0 : 2;
    }
}
