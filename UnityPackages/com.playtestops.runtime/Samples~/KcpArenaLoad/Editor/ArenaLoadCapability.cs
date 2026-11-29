using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;

namespace PlaytestOps.Samples.Load.Editor {
    /// <summary>Declares the opted-in arena load fixture after the game marks its KCP builds.</summary>
    internal sealed class ArenaLoadCapability : IPostprocessBuildWithReport {
        private const string Profile = "arena-load-v1";

        // Arena's own capability callback runs at 1100. The soak callback runs at 1200.
        public int callbackOrder => 1250;

        public void OnPostprocessBuild(BuildReport report) {
            if (report.summary.platform != BuildTarget.StandaloneWindows64 ||
                report.summary.result is BuildResult.Failed or BuildResult.Cancelled) return;

            string outputPath = Path.GetFullPath(report.summary.outputPath);
            string markerPath = Path.Combine(Path.GetDirectoryName(outputPath), "playtestops-streaming.json");
            if (!File.Exists(markerPath)) return;

            var marker = JObject.Parse(File.ReadAllText(markerPath));
            if (marker["launchProfiles"] is not JArray profiles) return;
            bool hasKcp = false;
            foreach (JToken profile in profiles) {
                if (string.Equals(profile.Value<string>(), "arena-kcp", StringComparison.Ordinal)) hasKcp = true;
                if (string.Equals(profile.Value<string>(), Profile, StringComparison.Ordinal)) return;
            }
            if (!hasKcp) return;

            profiles.Add(Profile);
            marker["loadMaxPlayers"] = ArenaLoadNetworkManager.Maximum_Fixture_Players;
            File.WriteAllText(markerPath, marker.ToString(Formatting.None), new UTF8Encoding(false));
        }
    }
}
