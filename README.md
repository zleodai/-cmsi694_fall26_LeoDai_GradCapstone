# PlaytestOps

Run Unity tests, build Windows players, control multiplayer sessions and investigate regressions from a local dashboard. The included **PlaytestOps Arena** is a small Mirror/KCP game with a playable host, clients and automated workloads.

## Try it on Windows x64

| Goal | Start here | What you need |
| --- | --- | --- |
| Try the multiplayer demo | Extract the Windows demo ZIP and double-click **Try-Arena.cmd** | A writable folder, a WebRTC-capable browser and a graphics device |
| Connect your project | Double-click **PlaytestOps.cmd** in the ZIP, then open **Editors** | Unity 6000.6 and the included Editor package |
| Work from the repository | Follow [Run from source](#run-from-source) | .NET 10 SDK and PowerShell |
| Run a branch rule | Open **Automations** and configure a [dedicated runner](docs/branch-automation.md) | Unity, Unity Version Control and a separate workspace |

The packaged demo includes the .NET runtime and a compiled game. It works without an open Unity Editor, Steam, a sandbox or a cloud login. GitHub's automatic **Source code** archives contain the source and build scripts. The Windows ZIP is a separate build artifact.

1. Extract the whole Windows ZIP to a short local path such as `C:\PlaytestOps`. Use an SSD for active workloads. If you received a checksum file, compare it with `Get-FileHash .\PlaytestOps-*-win-x64.zip` before extraction.
2. Open **Try-Arena.cmd** and use the page it opens. If the browser stays closed, visit [Streaming on localhost:5287](http://localhost:5287/Streaming). Check that **PlaytestOps Arena** and **Host + 1 client** are selected. Choose **Start streams**. Click a player to control it. Press **Esc** to return to the dashboard. Select **Focus view** to enlarge one player.
3. Choose **Stop session** before trying another workload. For a short test, open **Load tests**, set targets to `4, 8`, a 20-second hold and 10 seconds to settle. Save a profile to repeat the same test. Open **History** to find results after restarting.
4. Finish any active test, then press **Ctrl+C** in the launcher window to stop the dashboard. Closing a tab only disconnects the viewer.

The normal dashboard uses [localhost:5286](http://localhost:5286) and `PlaytestOps.Web\App_Data\playtestops.db`. The Arena uses `demo.db` in the same folder, keeps its own workload profiles and disables branch runners. Start the same launcher to see the same history. Stop the dashboard and back up `App_Data` before upgrading. You can move the complete stopped demo folder. Keep your own Unity build folders in their original locations.

[Dashboard guide](docs/dashboard-guide.md) · [Streaming controls](docs/streaming-workspace.md) · [Performance checks](docs/performance-analysis.md) · [Release validation](docs/release-verification.md)

## Run from source

Install the Windows x64 [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) and [PowerShell 7](https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-windows). Open PowerShell in the repository root. The first build restores packages from NuGet.

```powershell
.\Start-PlaytestOps.ps1 -Foreground -OpenBrowser
```

To build and try the Arena from source, install a licensed **Unity 6000.6.0f1** Editor with Windows build support. Close any previous Editor instance of the cached Arena. Run this command from the same directory.

```powershell
.\Start-PlaytestOps.ps1 -Demo -Port 5287 -Foreground -OpenBrowser
```

The launcher prepares a separate Unity project under `%LOCALAPPDATA%\PlaytestOps\Arena`, downloads Mirror 96.0.1 with a pinned SHA-256, restores Unity dependencies and builds the Windows player. Initial import and shader compilation can take several minutes. Repeat launches reuse a matching build. Use `-DemoDirectory D:\ArenaCache` for another cache location or `-UnityPath 'D:\Unity\Editor\Unity.exe'` for a nonstandard Editor installation. To inspect the sample project without launching a build, run `.\Tools\Prepare-Demo.ps1 -PrepareOnly` and open the path it prints in Unity Hub. The directory in `Samples` is the source template.

Use `-Port 5290` to change the address or `-NoBuild` to reuse a Release build. Omitting `-Foreground` starts a background process and prints its URL, process ID and log paths. After ending active runs, stop that instance using `Stop-Process -Id <ProcessId>` with its printed ID.

## Connect a Unity project

1. Open the project in Unity **6000.6 or later** on the dashboard PC. In **Window → Package Management → Package Manager**, choose **+ → Install package from disk** and select `UnityPackages/com.playtestops.editor/package.json` from this distribution. Keep the package folder in place. Unity resolves its Test Framework dependency.
2. On the dashboard’s **Editors** page, generate a pairing code. In Unity, open **Tools → PlaytestOps → Open PlaytestOps**, enter the dashboard origin (for example `http://localhost:5286`) and the code, then connect. The plug-in initially suggests port `5286` and remembers your last successful address.
3. Choose **Discover / refresh tests** in Unity, refresh the dashboard and run a project test. For Windows player builds, install the matching Windows build support for your scripting backend in Unity Hub, select the Windows profile and save its scenes. [Editor package setup](UnityPackages/com.playtestops.editor/README.md)

| To use | Additional setup on the machine |
| --- | --- |
| Build streaming and input | Install `UnityPackages/com.playtestops.runtime/package.json` from the **same distribution**. Enable the Unity Input System (New or Both), then build a fresh Windows x64 player through **Builds**. Select the successful build under **Streaming**. [Runtime setup](UnityPackages/com.playtestops.runtime/README.md) |
| KCP multiplayer, latency, soak or load | Use a game with the matching Mirror/KCP integration. The PlaytestOps Test arena has opt-in **KCP Arena Soak** and **KCP Arena Load** samples in the runtime package. Import the sample for the test, then rebuild. These modes run local players directly. [KCP latency](docs/latency-inducer.md) · [Load testing](docs/load-testing.md) |
| Unity Version Control | Install and sign in to the UVCS desktop client on the Windows Editor host, then open a UVCS workspace. The Editor looks for `PlasticSCM5\client\cm.exe` under the standard Program Files locations. [Editor integration](UnityPackages/com.playtestops.editor/README.md) |

### Optional installation for Steam multiplayer

For an existing game outside the dashboard, the [standalone Steam session launcher](Tools/SandboxieLauncher/README.md) in the source repository can start a preconfigured group and save a cleanup receipt. Dashboard streaming works independently of that tool.

1. Install the [Steam desktop client](https://store.steampowered.com/about/) and [Sandboxie Plus or Classic](https://sandboxie-plus.com/downloads/) on the Windows x64 dashboard host. Use the normal Steam session for the host. In Sandboxie, create one persistent box per additional player, run Steam inside each box and sign in manually with a **different account** in each session. Leave Steam running in each. Any configured box name works.
2. The dashboard finds Steam under the standard 32-bit Program Files folder and checks both `Sandboxie\Start.exe` and `Sandboxie-Plus\Start.exe` under Program Files. If your installations live elsewhere, set these variables in the PowerShell window **before starting the dashboard**. Replace both example paths with the real executable locations. Sandboxie needs its installed `SbieDll.dll` beside `Start.exe`.

   ```powershell
   $env:SteamSessions__SandboxieStartPath = 'D:\Apps\Sandboxie-Plus\Start.exe'
   $env:SteamSessions__SteamExecutablePath = 'D:\Games\Steam\steam.exe'
   ```

3. Build a supported Steam player through **Builds**. The separate **PlaytestOps Test** Unity project supplies the `steamMultiplayer` profile, Mirror/FizzySteamworks integration and a build step that writes `steam_appid.txt` with development App ID `480`. The dashboard checks the build’s Steam capability and artifacts. The bundled Arena is KCP only. Steam requires a separate Steam-capable project. [Steam example configuration](docs/steam-example-project.md)
4. On **Streaming**, select the successful Steam build, choose 2–4 total players, select **Steam multiplayer** and check one available box per client. If **Start streams** stays disabled, check the host and boxed Steam sessions, executable paths and number of selected boxes. The dashboard detects running Steam processes. Each account must also be signed in for the players to join. [Steam streaming setup and live validation](docs/steam-streaming.md)

## Verify and package a release

Use a clean checkout on Windows. [Verification instructions](docs/release-verification.md) list the prerequisites and which suites use fixtures. The packaging command also needs the Unity installation described above. It publishes the Windows x64 dashboard, verifies the Arena artifacts, and writes a ZIP and SHA-256 file to `output\releases`. Give each build a new version.

```powershell
.\Tools\Verify.ps1 -IncludeSoakFixture
.\Tools\Publish-PlaytestOps.ps1 -Version demo-local
.\Tools\Verify-Package.ps1 -Package .\output\releases\PlaytestOps-demo-local-win-x64.zip -CheckLaunchers
```

Publishing builds a fresh Arena project, even if you previously edited the sample cache. Only the verified Mirror download is shared. Use `-DemoDirectory D:\ArenaCache` for a different staging drive or `-KeepBuildDirectory` to inspect the Unity build and log after packaging. The ZIP includes the matching runtime and Editor packages and excludes saved sessions, credentials, the Unity Library and debug backup directory. It is unsigned. Test a clean extraction before handing it to another developer.

## Connected Unity dashboard

Run `PlaytestOps.Web` and pair a Unity Editor from the dashboard's **Editors** page. The Unity package is in `UnityPackages/com.playtestops.editor` (Unity 6000.6+).

Use **Automations** to configure branch-specific Unity checks, builds, load or soak tests, and promotions. [Set up a Main → Staging → Prod pipeline](docs/branch-automation.md).

**Build settings** (`/BuildSettings`) reads and modifies the connected Editor's active Windows build configuration. It includes build/profile options, global and profile scene lists, profile defines, Windows/shared Player Settings, rendering/backend/stripping/compiler options, icons, splash assets and stack traces. Values and capability notes come from the installed Editor version; there is no fixed dashboard preset that silently substitutes for Unity settings.

Settings writes are localhost-only, antiforgery-protected, exact-Editor-session-bound and optimistic-revision-checked. Save one setting at a time. Compile/import/Play Mode/test/build activity blocks edits; script reloads may temporarily disconnect the Editor. An interrupted response is **not** proof that the edit failed: refresh before retrying. The page does not build, switch platform or activate another profile.

See [Windows build settings coverage, formats and safety](docs/windows-build-settings.md) for scope, adapters, exclusions and verification boundaries.

**Builds** (`/Builds`, Editor package 0.5.0+) starts local Windows player builds with a fresh server-issued ID and a new `Builds/PlaytestOps/<id>/Player.exe` output. Build history and all captured debug/warning/error entries are persisted in SQLite and remain readable after disconnect/restart. A worker streams logs during Unity's synchronous build call. Each result retains an artifact manifest and executable SHA-256 on the Editor host; it does not launch the player or deploy remotely.

See [Windows build execution and recovery](docs/windows-build-execution.md) for profile fidelity, output ownership, bounds, unknown-result recovery and proof boundaries. The supplied launchers apply database migrations on startup. Direct production hosting requires explicit migration.

**Steam streaming** (`/Streaming`) can launch an approved Steam-capable build with the normal Steam session as host and selected Sandboxie clients. See [Steam streaming setup and use](docs/steam-streaming.md) for prerequisites, local path configuration and evidence limits.

**KCP latency testing** (`/Streaming`) adds adjustable game-network delay during a local multiplayer session. Expand **Game network latency (KCP)** to apply an added RTT range or reset it, and view measured per-client game RTT. See [Local KCP latency inducer](docs/latency-inducer.md) for usage and validation results.

**Soak tests** (`/Soaks`) runs an approved Windows KCP arena for 5–120 minutes with 2–4 total players. In the PlaytestOps Test project, import the [runtime package’s arena soak sample](UnityPackages/com.playtestops.runtime/README.md#running-an-unattended-soak), then build the player through **Builds**. Select the build, player count, duration and activity seed under **Soak tests**. Headless mode keeps running after you close the browser. Keep the dashboard process open. Open the run from history to see per-player CPU, memory, game latency, activity, errors, threshold findings and cleanup.

When the dashboard is already reachable from another device, **Soak tests** also displays read-only history and live reports there. Starting and cancelling use the localhost dashboard.

### Investigating a soak run

Open **Soak tests** in your current dashboard. The demo and your normal workspace have separate run histories.

Open a report from **Soak tests → Recent runs** and choose a player in **Player timeline**. Click a spike or its peak button to move the playhead to that reading. Zoom into a shorter window to compare CPU, private and resident memory, GPU and game ping at the same instant. **Near playhead** shows timestamped logs for the selected player and shared run events. Clicking a log time moves the graphs back to that moment. The playback controls advance through the recorded telemetry and logs.

New runs write one sample per player per second to the dashboard's SQLite database. Older reports use their original sampling cadence. CPU is the process's share of total machine capacity. Private memory measures committed private bytes, while working set measures resident bytes. Client ping comes from the game's network transport. The host uses a local connection.

Select **Enable rendering for GPU measurements** when starting a run to collect the busiest Windows GPU engine's utilization for each player process. Headless runs omit GPU measurements. A gap indicates missing data. Unity console messages use the player's UTC log timestamp when supported by the build, or the dashboard's UTC receipt time for older builds. Log overflow appears as a warning in the stream.

For unattended qualification on the dashboard machine, `python Tools/SoakVerification/verify.py --help` lists the options for starting a run and verifying its report and released resources. The verifier keeps the evidence local and prints one summary on completion.

### Comparing builds

Open **Soak tests → Compare saved runs**. Select a baseline, click **Use baseline**, then choose a candidate and click **Compare runs**. Both runs must have finished with recorded samples in the same project and scenario. You can also open **Compare this run** on a saved report. On the dashboard machine, saving a baseline makes it the default for that project and scenario after restart. Other devices can view comparisons.

The page shows both build IDs and compares matching players over the shorter recorded duration. Each metric shows its unit, sample count and coverage. The change is candidate minus baseline. Relative change uses the magnitude of the baseline and is unavailable for a zero baseline. Missing counters and insufficient coverage are labeled in the table. Use either timeline link beside a player to investigate the original samples and logs.

Check **Run setup** for changes such as player count, seed, graphics, sampling interval or machine. The build configuration hash identifies Unity build settings. Runs recorded before machine capture was added display **Not recorded**. For staged multiplayer capacity measurements, see [load testing](docs/load-testing.md).
