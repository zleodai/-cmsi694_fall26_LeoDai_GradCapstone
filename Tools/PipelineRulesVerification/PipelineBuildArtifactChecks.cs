using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PlaytestOps.Web.Bridge;
using PlaytestOps.Web.Data;

internal static class PipelineBuildArtifactChecks
{
    public static async Task RunAsync(IServiceProvider services, string workspace)
    {
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var registry = new BridgeRegistry();
        using var monitor = new RunMonitor(scopes, registry, NullLogger<RunMonitor>.Instance);
        using var builds = new BuildExecutionService(scopes, registry, monitor);
        var project = Guid.NewGuid().ToString("N");
        var id = Guid.NewGuid().ToString("N");
        var revision = new string('a', 64);
        var started = DateTime.UtcNow;
        var output = Path.Combine(workspace, "Builds", "PlaytestOps", id);
        Directory.CreateDirectory(Path.Combine(output, "Player_Data"));
        File.WriteAllText(Path.Combine(output, ".playtestops-build"), "");
        byte[] bytes = [1, 2, 3];
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        File.WriteAllBytes(Path.Combine(output, "Player.exe"), bytes);
        File.WriteAllBytes(Path.Combine(output, "Player_Data", "level0"), []);
        string library = Path.Combine(output, "UnityPlayer.dll");

        void Manifest(string dataPath = "Player_Data/level0", long dataSize = 0, string? playerHash = null,
            bool omitDataHash = false)
        {
            var manifest = new
            {
                protocolVersion = 1, buildId = id, requestedUtc = started, finishedUtc = DateTime.UtcNow,
                durationSeconds = 0, totalBytes = 6, totalWarnings = 0, totalErrors = 0,
                revision, sourceRevision = revision, unityVersion = "6000.6", profilePath = "",
                activeTarget = "StandaloneWindows64", result = "Succeeded", artifactListTruncated = false,
                artifacts = new object[]
                {
                    new { path = "Player.exe", bytes = 3L, sha256 = playerHash ?? hash },
                    new { path = "UnityPlayer.dll", bytes = 3L, sha256 = hash },
                    omitDataHash ? (object)new { path = dataPath, bytes = dataSize }
                                 : new { path = dataPath, bytes = dataSize, sha256 = "" }
                }
            };
            File.WriteAllText(Path.Combine(output, "build-manifest.json"), JsonSerializer.Serialize(manifest));
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        async Task Verify(bool accepted, bool recorded, string label)
        {
            var result = await builds.RegisterPipelineBuildAsync(project, workspace, id, revision, started, CancellationToken.None);
            if ((result.BuildId == id && result.Error is null) != accepted ||
                await db.UnityBuilds.AnyAsync(b => b.Id == id) != recorded)
                throw new InvalidOperationException($"{label}. Registration returned {result}.");
            Console.WriteLine("PASS " + label);
        }

        Manifest();
        await Verify(false, false, "A missing runtime library blocks registration");
        File.WriteAllBytes(library, [3, 2, 1]);
        await Verify(false, false, "A same-size runtime library with a different hash blocks registration");
        File.WriteAllBytes(library, bytes);
        Manifest(dataSize: 1);
        await Verify(false, false, "A size mismatch in an unhashed artifact blocks registration");
        Manifest(dataPath: "PLAYER.EXE", dataSize: 3);
        await Verify(false, false, "Duplicate manifest paths are rejected");
        Manifest(playerHash: "");
        await Verify(false, false, "The executable must have a SHA-256 identity");
        Manifest();
        await Verify(true, true, "An ordinary non-streaming build can register an empty data file");
        Manifest(omitDataHash: true);
        await Verify(true, true, "An optional artifact hash can be absent when file size matches");
        await Verify(true, true, "Retrying a valid registration succeeds");
        File.Delete(library);
        await Verify(false, true, "Reusing an existing build fails if its runtime library has disappeared");
    }
}
