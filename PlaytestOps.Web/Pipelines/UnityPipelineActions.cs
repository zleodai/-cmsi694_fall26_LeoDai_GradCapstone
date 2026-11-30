using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Bridge;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Loads;
using PlaytestOps.Web.Soaks;
using PlaytestOps.Web.Streaming;

namespace PlaytestOps.Web.Pipelines;

public sealed class UnityPipelineActions(IServiceScopeFactory scopes, BuildExecutionService builds,
    SoakCoordinator soaks, LoadCoordinator loads, IServer server) : IPipelineActions
{
    private static readonly TimeSpan UnityTimeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    public async Task<PipelineActionResult> ExecuteAsync(PipelineStep step, PipelineActionContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(context.EvidenceDirectory);
        return step.Kind switch
        {
            "Style" => await PipelineStyleCheck.RunAsync(context, ct),
            "EditMode" or "PlayMode" => await RunTestsAsync(step, context, ct),
            "Build" => await RunBuildAsync(context, ct),
            "Load" => await RunLoadAsync(step, context, ct),
            "Soak" => await RunSoakAsync(step, context, ct),
            _ => new(false, $"Unsupported Unity pipeline action '{step.Kind}'.")
        };
    }

    private static async Task<PipelineActionResult> RunTestsAsync(PipelineStep step, PipelineActionContext context, CancellationToken ct)
    {
        var filter = step.Filter;
        if (string.IsNullOrWhiteSpace(filter) || filter.StartsWith('-') || filter.Contains('"') || filter.Any(char.IsControl))
            return new(false, $"{step.Kind} requires a valid Unity Test Framework filter.");

        var xmlPath = Path.Combine(context.EvidenceDirectory, "test-results.xml");
        var logPath = Path.Combine(context.EvidenceDirectory, "unity-test.log");
        var xmlUrl = $"/api/pipelines/runs/{context.RunId}/evidence/{context.StepId}/test-results.xml";
        if (File.Exists(xmlPath) || File.Exists(logPath))
            return new(false, "This step already has test evidence. A new run is required.");

        // Unity Test Framework exits on completion. -quit could terminate Play Mode early.
        var exitCode = await RunUnityAsync(context.Binding, logPath,
            ["-runTests", "-testPlatform", step.Kind.ToLowerInvariant(), "-testFilter", filter, "-testResults", xmlPath], ct);
        if (!File.Exists(xmlPath))
            return new(false, $"{step.Kind} exited with code {exitCode} without producing NUnit results. See the Unity log.");
        try
        {
            using var xml = XmlReader.Create(xmlPath, new XmlReaderSettings
            {
                Async = true,
                DtdProcessing = DtdProcessing.Prohibit,
                MaxCharactersInDocument = 32 * 1024 * 1024
            });
            var document = await XDocument.LoadAsync(xml, LoadOptions.None, ct);
            return EvaluateTestResults(document, step.Kind, exitCode) with { ReportUrl = xmlUrl };
        }
        catch (XmlException)
        {
            return new(false, $"{step.Kind} produced unreadable NUnit results. See the Unity log.");
        }
    }

    internal static PipelineActionResult EvaluateTestResults(XDocument document, string mode, int exitCode)
    {
        var run = document.Root;
        var cases = run?.Descendants("test-case").ToArray() ?? [];
        if (run?.Name != "test-run" || cases.Length == 0)
            return new(false, $"{mode} produced no NUnit test cases. Check the filter and Unity log.");

        var passed = cases.Count(test => (string?)test.Attribute("result") == "Passed" &&
            (string?)test.Attribute("runstate") is null or "Runnable" or "Explicit");
        var complete = (string?)run.Attribute("result") == "Passed" &&
            CountMatches(run, "total", cases.Length) && CountMatches(run, "passed", cases.Length) &&
            CountMatches(run, "failed", 0) && CountMatches(run, "skipped", 0) && CountMatches(run, "inconclusive", 0);
        return exitCode == 0 && complete && passed == cases.Length
            ? new(true, $"{mode} passed all {passed} matched NUnit tests.")
            : new(false, $"{mode} passed {passed} of {cases.Length} reported NUnit tests. Unity exit code {exitCode}.");
    }

    private static bool CountMatches(XElement run, string attribute, int expected) =>
        int.TryParse((string?)run.Attribute(attribute), NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count == expected;

    private async Task<PipelineActionResult> RunBuildAsync(PipelineActionContext context, CancellationToken ct)
    {
        var buildId = OperationId(context, "Build");
        var revision = RevisionIdentity(context);
        var output = Path.Combine(context.Binding.Workspace, "Builds", "PlaytestOps", buildId);
        var logPath = Path.Combine(context.EvidenceDirectory, "unity-build.log");
        var reportUrl = $"/Builds/{buildId}";

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var existing = await db.UnityBuilds.AsNoTracking().SingleOrDefaultAsync(build => build.Id == buildId, ct);
        if (existing is not null)
        {
            if (existing.State != "Succeeded" || existing.ProjectId != context.Binding.ProjectId ||
                existing.OutputPath != output || !File.Exists(existing.ExecutablePath) ||
                !await MatchesSourceAsync(existing, revision, ct))
                return new(false, "The saved pipeline build does not match this step and source revision.", ReportUrl: reportUrl);
            return new(true, $"Windows64 build for changeset {context.Revision} was already registered.", buildId, reportUrl);
        }

        if (Directory.Exists(output) || File.Exists(output) || File.Exists(logPath))
            return new(false, "This step already has build output or evidence. A new run is required.");
        using var isolated = await PipelineBuildWorkspace.CreateAsync(context.Binding.Workspace, ct);
        var isolatedOutput = Path.Combine(isolated.ProjectPath, "Builds", "PlaytestOps", buildId);
        var isolatedManifest = Path.Combine(isolatedOutput, "build-manifest.json");
        var requestedAt = DateTime.UtcNow;
        var exitCode = await RunUnityAsync(context.Binding with { Workspace = isolated.ProjectPath }, logPath,
            ["-nographics", "-quit", "-buildTarget", "Win64", "-executeMethod",
             "PlaytestOps.Editor.WindowsBuildExecution.BuildForPipeline", "-playtestOpsBuildId", buildId,
             "-playtestOpsSourceRevision", revision], ct);

        if (File.Exists(isolatedManifest))
        {
            StreamingArtifactValidator.CheckOrdinaryPath(isolatedManifest);
            File.Copy(isolatedManifest, Path.Combine(context.EvidenceDirectory, "build-manifest.json"));
        }
        if (exitCode != 0 || !File.Exists(isolatedManifest))
            return new(false, $"Unity exited with code {exitCode} without a confirmed Windows64 player. See the build log.");

        await isolated.PublishAsync(isolatedOutput, output, ct);
        var registered = await builds.RegisterPipelineBuildAsync(context.Binding.ProjectId, context.Binding.Workspace,
            buildId, revision, requestedAt, ct);
        return registered.Error is not null
            ? new(false, registered.Error)
            : new(true, $"Built and verified a fresh Windows64 player for changeset {context.Revision}.", buildId, reportUrl);
    }

    private async Task<PipelineActionResult> RunLoadAsync(PipelineStep step, PipelineActionContext context, CancellationToken ct)
    {
        if (context.BuildId is not { } buildId || !await OwnsBuildAsync(context, buildId, ct))
            return new(false, "Load requires a successful build from this source revision.");
        var targets = step.Players ?? [4, 8];
        var request = new LoadRequest(OperationId(context, "Load"), buildId, targets, HoldSeconds: 30,
            SettleSeconds: 15, JoinBatchSize: 4, JoinIntervalSeconds: 2, Seed: 39, new LoadThresholds());
        var start = await loads.RequestAsync(request, GetLocalOrigin(), ct);
        if (start.Error is not null || start.RunId is not { } id)
            return new(false, start.Error ?? "Load could not start.");

        var reportUrl = $"/Loads?id={id}";
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(5 + targets.Length * 4));
            while (true)
            {
                var run = await db.LoadRuns.AsNoTracking().SingleAsync(row => row.Id == id, deadline.Token);
                if (run.State == "Finished")
                {
                    if (run.Verdict != "Passed" || run.CleanupOutcome != "Released")
                        return new(false, $"Load verdict {run.Verdict}. Cleanup {run.CleanupOutcome}. {run.StopReason}", ReportUrl: reportUrl);
                    var report = JsonSerializer.Deserialize<LoadReport>(run.ReportJson);
                    var complete = report is not null && report.Stages.Select(stage => stage.Target).SequenceEqual(targets) &&
                        report.Stages.All(stage => stage.Verdict == "Passed" && stage.Errors == 0);
                    if (!complete || await LoadReportedErrorsAsync(db, id, deadline.Token))
                        return new(false, "Load did not confirm every stage passed with zero game errors.", ReportUrl: reportUrl);

                    return new(true, $"Load passed at {string.Join(" and ", targets)} players with zero game errors and confirmed cleanup.", ReportUrl: reportUrl);
                }
                if (run.State == "CleaningUp" && run.CleanupOutcome == "Pending")
                    return new(false, "Load player cleanup remains unconfirmed.", ReportUrl: reportUrl);
                await Task.Delay(PollInterval, deadline.Token);
            }
        }
        catch (OperationCanceledException)
        {
            await loads.CancelAsync(id, CancellationToken.None);
            await WaitForCleanupAsync(async token => await db.LoadRuns.AsNoTracking().AnyAsync(
                row => row.Id == id && (row.State == "Finished" || row.CleanupOutcome == "Pending"), token));
            ct.ThrowIfCancellationRequested();
            return new(false, "Load did not finish before its pipeline deadline.", ReportUrl: reportUrl);
        }
    }

    private async Task<PipelineActionResult> RunSoakAsync(PipelineStep step, PipelineActionContext context, CancellationToken ct)
    {
        if (context.BuildId is not { } buildId || !await OwnsBuildAsync(context, buildId, ct))
            return new(false, "Soak requires a successful build from this source revision.");
        if (step.Players is { Length: not 1 })
            return new(false, "Choose a single player count for the soak.");
        var playerCount = step.Players?[0] ?? 2;
        var request = new SoakRequest(OperationId(context, "Soak"), buildId, PlayerCount: playerCount,
            DurationMinutes: step.Minutes, Seed: 38, SoakThresholds.Default);
        // Soak admission includes launch after the row is durably saved. Finish
        // admission so cancellation can always address the owned run by ID.
        ct.ThrowIfCancellationRequested();
        var start = await soaks.RequestAsync(request, GetLocalOrigin(), CancellationToken.None);
        if (start.Error is not null || start.RunId is not { } id)
            return new(false, start.Error ?? "Soak could not start.",
                ReportUrl: start.RunId is { } rejectedId && start.Status != 409 ? $"/Soaks?id={rejectedId}" : null);

        var reportUrl = $"/Soaks?id={id}";
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(step.Minutes + 5));
            while (true)
            {
                var run = await db.SoakRuns.AsNoTracking().SingleAsync(row => row.Id == id, deadline.Token);
                if (run.State == "Finished")
                {
                    if (run.Verdict != "Passed" || run.CleanupOutcome != "Released")
                        return new(false, $"Soak verdict {run.Verdict}. Cleanup {run.CleanupOutcome}. {run.StopReason}", ReportUrl: reportUrl);
                    var report = JsonSerializer.Deserialize<SoakRunReport>(run.ReportJson);
                    var loggedErrors = await db.SoakPlayerLogs.AnyAsync(log => log.RunId == id &&
                        (log.Level == "Error" || log.Level == "Assert" || log.Level == "Exception"), deadline.Token);
                    if (run.ElapsedSeconds < step.Minutes * 60 || report?.Players.Count != request.PlayerCount ||
                        report.Players.Any(player => player.Errors != 0) || loggedErrors)
                        return new(false, "Soak did not confirm the requested duration with zero game errors.", ReportUrl: reportUrl);

                    return new(true, $"Soak passed at {playerCount} players for {step.Minutes} minutes with zero game errors and confirmed cleanup.", ReportUrl: reportUrl);
                }
                if (run.State == "CleaningUp" && run.CleanupOutcome == "Pending")
                    return new(false, "Soak player cleanup remains unconfirmed.", ReportUrl: reportUrl);
                await Task.Delay(PollInterval, deadline.Token);
            }
        }
        catch (OperationCanceledException)
        {
            await soaks.CancelAsync(id, CancellationToken.None);
            await WaitForCleanupAsync(async token => await db.SoakRuns.AsNoTracking().AnyAsync(
                row => row.Id == id && (row.State == "Finished" || row.CleanupOutcome == "Pending"), token));
            ct.ThrowIfCancellationRequested();
            return new(false, "Soak did not finish before its pipeline deadline.", ReportUrl: reportUrl);
        }
    }

    private async Task<bool> OwnsBuildAsync(PipelineActionContext context, string buildId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var build = await db.UnityBuilds.AsNoTracking().SingleOrDefaultAsync(row => row.Id == buildId &&
            row.State == "Succeeded" && row.ProjectId == context.Binding.ProjectId && row.SessionId == "", ct);
        return build is not null && await MatchesSourceAsync(build, RevisionIdentity(context), ct);
    }

    private static async Task<bool> MatchesSourceAsync(Models.UnityBuild build, string sourceRevision, CancellationToken ct)
    {
        try
        {
            StreamingArtifactValidator.CheckOrdinaryPath(build.ManifestPath);
            await using var stream = File.OpenRead(build.ManifestPath);
            if (stream.Length is <= 0 or > 8 * 1024 * 1024) return false;
            using var manifest = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 16 }, ct);
            var root = manifest.RootElement;
            return root.GetProperty("sourceRevision").GetString() == sourceRevision &&
                root.GetProperty("buildId").GetString() == build.Id && root.GetProperty("revision").GetString() == build.Revision;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return false;
        }
    }

    private static async Task<bool> LoadReportedErrorsAsync(ApplicationDbContext db, string id, CancellationToken ct)
    {
        await foreach (var json in db.LoadSamples.AsNoTracking().Where(sample => sample.RunId == id)
            .Select(sample => sample.ObservationsJson).AsAsyncEnumerable().WithCancellation(ct))
        {
            var observation = JsonSerializer.Deserialize<LoadObservation>(json);
            if (observation is null || observation.Players.Any(player => player.Errors > 0 ||
                player.Logs.Any(log => log.Level.Equals("error", StringComparison.OrdinalIgnoreCase) ||
                    log.Level.Equals("assert", StringComparison.OrdinalIgnoreCase) ||
                    log.Level.Equals("exception", StringComparison.OrdinalIgnoreCase)))) return true;
        }
        return false;
    }

    private static async Task WaitForCleanupAsync(Func<CancellationToken, Task<bool>> settled)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        try
        {
            while (!await settled(timeout.Token)) await Task.Delay(PollInterval, timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
    }

    private string GetLocalOrigin()
    {
        var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
        foreach (var address in addresses ?? [])
            if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)
                return uri.GetLeftPart(UriPartial.Authority);

        throw new InvalidOperationException("Load and soak require a dashboard HTTP listener on localhost or a loopback IP.");
    }

    private static async Task<int> RunUnityAsync(PipelineBinding binding, string logPath, string[] arguments, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(binding.UnityExe) || !File.Exists(binding.UnityExe) ||
            !Path.IsPathFullyQualified(binding.Workspace) || !File.Exists(Path.Combine(binding.Workspace, "ProjectSettings", "ProjectVersion.txt")))
            throw new InvalidOperationException("The pipeline binding requires an installed Windows Unity Editor and a prepared Unity workspace.");

        var start = new ProcessStartInfo(binding.UnityExe)
        {
            WorkingDirectory = binding.Workspace,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-batchmode", "-projectPath", binding.Workspace, "-logFile", logPath }.Concat(arguments))
            start.ArgumentList.Add(argument);

        // The shared Windows job owns the Editor and its children from process
        // creation, including on cancellation or an abrupt dashboard exit.
        using var job = new SoakProcessJob();
        using var editor = job.Start(start);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(UnityTimeout);
        try
        {
            await editor.WaitForExitAsync(deadline.Token);
            return editor.ExitCode ?? throw new InvalidOperationException("Unity exited without a process result.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Unity did not exit within {UnityTimeout.TotalMinutes} minutes. See the Unity log.");
        }
        finally { await job.FinishAsync(); }
    }

    private static string OperationId(PipelineActionContext context, string action) =>
        Hash($"{context.RunId}\n{context.StepId}\n{action}")[..32];

    private static string RevisionIdentity(PipelineActionContext context) =>
        Hash($"{context.Binding.Repository}\n{context.Branch}\n{context.Revision.ToString(CultureInfo.InvariantCulture)}");

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
