using System;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace PlaytestOps.Samples.Soak.Editor
{
    sealed class ArenaSoakCapability : IPostprocessBuildWithReport
    {
        [Serializable] sealed class Profiles { public string[] launchProfiles; }
        // The arena's postprocessor at 1100 advertises KCP only when its required scenes are present.
        public int callbackOrder => 1200;

        public void OnPostprocessBuild(BuildReport report)
        {
            if (report.summary.platform != BuildTarget.StandaloneWindows64 ||
                report.summary.result == BuildResult.Failed || report.summary.result == BuildResult.Cancelled) return;
            var path = Path.Combine(Path.GetDirectoryName(report.summary.outputPath), "playtestops-streaming.json");
            if (!File.Exists(path)) return;
            var json = File.ReadAllText(path);
            var profiles = JsonUtility.FromJson<Profiles>(json)?.launchProfiles;
            if (profiles == null || !profiles.Contains("arena-kcp") || profiles.Contains("arena-soak-v1")) return;
            // Preserve unrelated capability fields emitted by the SDK and game postprocessors.
            var marker = Newtonsoft.Json.Linq.JObject.Parse(json);
            ((Newtonsoft.Json.Linq.JArray)marker["launchProfiles"]).Add("arena-soak-v1");
            File.WriteAllText(path, marker.ToString(Newtonsoft.Json.Formatting.None), new UTF8Encoding(false));
        }
    }
}
