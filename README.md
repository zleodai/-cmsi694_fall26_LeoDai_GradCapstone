# PlaytestOps

Run Unity tests, build Windows players, and inspect multiplayer sessions from a local dashboard.

## Start here

On Windows with the .NET 10 SDK installed, open PowerShell in this repository and run:

```powershell
.\Start-PlaytestOps.ps1 -Foreground
```

Open [the local dashboard](http://localhost:5286). Press **Ctrl+C** in the same terminal to stop it. For your first test, install the Editor package from this checkout, pair Unity through **Editors**, then open **Tests**.

[Dashboard usage guide](docs/dashboard-guide.md) · [Branch automation setup](docs/branch-automation.md)

## Connected Unity dashboard

Run `PlaytestOps.Web` and pair a Unity Editor from the dashboard's **Editors** page. The Unity package is in `UnityPackages/com.playtestops.editor` (Unity 6000.6+).

Use **Automations** to configure branch-specific Unity checks, builds, load or soak tests, and promotions. [Set up a Main → Staging → Prod pipeline](docs/branch-automation.md).

**Build settings** (`/BuildSettings`) reads and modifies the connected Editor's active Windows build configuration. It includes build/profile options, global and profile scene lists, profile defines, Windows/shared Player Settings, rendering/backend/stripping/compiler options, icons, splash assets and stack traces. Values and capability notes come from the installed Editor version; there is no fixed dashboard preset that silently substitutes for Unity settings.

Settings writes are localhost-only, antiforgery-protected, exact-Editor-session-bound and optimistic-revision-checked. Save one setting at a time. Compile/import/Play Mode/test/build activity blocks edits; script reloads may temporarily disconnect the Editor. An interrupted response is **not** proof that the edit failed: refresh before retrying. The page does not build, switch platform or activate another profile.

See [Windows build settings coverage, formats and safety](docs/windows-build-settings.md) for scope, adapters, exclusions and verification boundaries.

**Builds** (`/Builds`, Editor package 0.5.0+) starts local Windows player builds with a fresh server-issued ID and a new `Builds/PlaytestOps/<id>/Player.exe` output. Build history and all captured debug/warning/error entries are persisted in SQLite and remain readable after disconnect/restart. A worker streams logs during Unity's synchronous build call. Each result retains an artifact manifest and executable SHA-256 on the Editor host; it does not launch the player or deploy remotely.

See [Windows build execution and recovery](docs/windows-build-execution.md) for profile fidelity, output ownership, bounds, unknown-result recovery and proof boundaries. Apply EF migrations before production startup; Development startup migrates automatically.

**Steam streaming** (`/Streaming`) can launch an approved Steam-capable build with the normal Steam session as host and selected Sandboxie clients. See [Steam streaming setup and use](docs/steam-streaming.md) for prerequisites, local path configuration and evidence limits.

**KCP latency testing** (`/Streaming`) adds adjustable game-network delay during a local multiplayer session. Expand **Game network latency (KCP)** to apply an added RTT range or reset it, and view measured per-client game RTT. See [Local KCP latency inducer](docs/latency-inducer.md) for usage and validation results.

**Soak tests** (`/Soaks`) runs an approved Windows KCP arena for 5–120 minutes with 2–4 total players. In the PlaytestOps Test project, import the [runtime package’s arena soak sample](UnityPackages/com.playtestops.runtime/README.md#running-an-unattended-soak), then build the player through **Builds**. Select the build, player count, duration and activity seed under **Soak tests**. Once started, the session runs headlessly while the dashboard is closed. Open the run from history to see per-player CPU, memory, game latency, activity, errors, threshold findings and cleanup.

When the dashboard is already reachable from another device, **Soak tests** also displays read-only history and live reports there. Starting and cancelling use the localhost dashboard.

### Investigating a soak run

From the repository root, run `dotnet run --project PlaytestOps.Web --launch-profile http` and open [Soak tests](http://localhost:5282/Soaks). The development profile applies pending migrations to the configured SQLite database on startup.

Open a report from **Soak tests → Recent runs** and choose a player in **Player timeline**. Click a spike or its peak button to move the playhead to that reading. Zoom into a shorter window to compare CPU, private and resident memory, GPU and game ping at the same instant. **Near playhead** shows timestamped logs for the selected player and shared run events. Clicking a log time moves the graphs back to that moment. The playback controls advance through the recorded telemetry and logs.

New runs write one sample per player per second to the dashboard's SQLite database. Older reports use their original sampling cadence. CPU is the process's share of total machine capacity. Private memory measures committed private bytes, while working set measures resident bytes. Client ping comes from the game's network transport. The host uses a local connection.

Select **Enable rendering for GPU measurements** when starting a run to collect the busiest Windows GPU engine's utilization for each player process. Headless runs omit GPU measurements. A gap indicates missing data. Unity console messages use the player's UTC log timestamp when supported by the build, or the dashboard's UTC receipt time for older builds. Log overflow appears as a warning in the stream.

For unattended qualification on the dashboard machine, `python Tools/SoakVerification/verify.py --help` lists the options for starting a run and verifying its report and released resources. The verifier keeps the evidence local and prints one summary on completion.

### Comparing builds

Open **Soak tests → Compare saved runs**. Select a baseline, click **Use baseline**, then choose a candidate and click **Compare runs**. Both runs must have finished with recorded samples in the same project and scenario. You can also open **Compare this run** on a saved report. On the dashboard machine, saving a baseline makes it the default for that project and scenario after restart. Other devices can view comparisons.

The page shows both build IDs and compares matching players over the shorter recorded duration. Each metric shows its unit, sample count and coverage. The change is candidate minus baseline. Relative change uses the magnitude of the baseline and is unavailable for a zero baseline. Missing counters and insufficient coverage are labeled in the table. Use either timeline link beside a player to investigate the original samples and logs.

Check **Run setup** for changes such as player count, seed, graphics, sampling interval or machine. The build configuration hash identifies Unity build settings. Runs recorded before machine capture was added display **Not recorded**. Staged load runs are outside this release.
