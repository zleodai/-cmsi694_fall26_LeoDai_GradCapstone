using System;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace PlaytestOps.Arena.Editor
{
    /// <summary>Declares the game-owned adapter after the optional streaming SDK writes its marker.</summary>
    sealed class ArenaStreamingBuildCapability : BuildPlayerProcessor, IPostprocessBuildWithReport
    {
        const string LobbyScene = "Assets/PlaytestOpsArena/Scenes/ArenaLobby.unity";
        const string GameScene = "Assets/PlaytestOpsArena/Scenes/ArenaGame.unity";
        static string pendingOutputPath;

        public override int callbackOrder => 1100;

        [Serializable] sealed class Capability
        {
            public int protocolVersion;
            public string packageVersion, buildGuid, capture, input, transport;
            public string[] launchProfiles;
        }
        public override void PrepareForBuild(BuildPlayerContext context)
        {
            pendingOutputPath = null;
            var options = context.BuildPlayerOptions;
            var scenes = options.scenes;
            if (options.target == BuildTarget.StandaloneWindows64 && scenes != null && scenes.Length > 1 &&
                scenes[0] == LobbyScene && Array.IndexOf(scenes, GameScene, 1) >= 0)
                pendingOutputPath = Path.GetFullPath(options.locationPathName);
        }

        public void OnPostprocessBuild(BuildReport report)
        {
            string expectedOutputPath = pendingOutputPath;
            pendingOutputPath = null;
            if (expectedOutputPath == null || report.summary.platform != BuildTarget.StandaloneWindows64 ||
                report.summary.result == BuildResult.Failed || report.summary.result == BuildResult.Cancelled) return;
            string outputPath = Path.GetFullPath(report.summary.outputPath);
            if (!string.Equals(outputPath, expectedOutputPath, StringComparison.OrdinalIgnoreCase)) return;
            string marker = Path.Combine(Path.GetDirectoryName(outputPath), "playtestops-streaming.json");
            if (!File.Exists(marker)) return;
            var capability = JsonUtility.FromJson<Capability>(File.ReadAllText(marker));
            if (capability == null || capability.protocolVersion != 1) throw new BuildFailedException("Unexpected streaming capability marker.");
            capability.launchProfiles = new[] { "arena-kcp" };
            File.WriteAllText(marker, JsonUtility.ToJson(capability), new UTF8Encoding(false));
        }
    }
}
