PlaytestOps Repo

Author: Leo Dai
Class: CMSI 694
Semester: Fall 2026

## Connected Unity dashboard

Run `PlaytestOps.Web` and pair a Unity Editor from the dashboard's **Editors** page. The Unity package is in `UnityPackages/com.playtestops.editor` (Unity 6000.6+).

**Build settings** (`/BuildSettings`) reads and modifies the connected Editor's active Windows build configuration. It includes build/profile options, global and profile scene lists, profile defines, Windows/shared Player Settings, rendering/backend/stripping/compiler options, icons, splash assets and stack traces. Values and capability notes come from the installed Editor version; there is no fixed dashboard preset that silently substitutes for Unity settings.

Settings writes are localhost-only, antiforgery-protected, exact-Editor-session-bound and optimistic-revision-checked. Save one setting at a time. Compile/import/Play Mode/test/build activity blocks edits; script reloads may temporarily disconnect the Editor. An interrupted response is **not** proof that the edit failed: refresh before retrying. The page does not build, switch platform or activate another profile.

See [Windows build settings coverage, formats and safety](docs/windows-build-settings.md) for scope, adapters, exclusions and verification boundaries.

**Builds** (`/Builds`, Editor package 0.5.0+) starts local Windows player builds with a fresh server-issued ID and a new `Builds/PlaytestOps/<id>/Player.exe` output. Build history and all captured debug/warning/error entries are persisted in SQLite and remain readable after disconnect/restart. A worker streams logs during Unity's synchronous build call. Each result retains an artifact manifest and executable SHA-256 on the Editor host; it does not launch the player or deploy remotely.

See [Windows build execution and recovery](docs/windows-build-execution.md) for profile fidelity, output ownership, bounds, unknown-result recovery and proof boundaries. Apply EF migrations before production startup; Development startup migrates automatically.

**Steam streaming** (`/Streaming`) can launch an approved Steam-capable build with the normal Steam session as host and selected Sandboxie clients. See [Steam streaming setup and use](docs/steam-streaming.md) for prerequisites, local path configuration and evidence limits.

**KCP latency testing** (`/Streaming`) adds adjustable game-network delay during a local multiplayer session. Expand **Game network latency (KCP)** to apply an added RTT range or reset it, and view measured per-client game RTT. See [Local KCP latency inducer](docs/latency-inducer.md) for usage and validation results.

**Soak tests** (`/Soaks`) runs an approved Windows KCP arena for 5–120 minutes with 2–4 total players. In the PlaytestOps Test project, import the [runtime package’s arena soak sample](UnityPackages/com.playtestops.runtime/README.md#running-an-unattended-soak), then build the player through **Builds**. Select the build, player count, duration and activity seed under **Soak tests**. Once started, the session runs headlessly while the dashboard is closed. Open the run from history to see per-player CPU, memory, game latency, activity, errors, threshold findings and cleanup.

When the dashboard is already reachable from another device, **Soak tests** also displays read-only history and live reports there. Starting and cancelling use the localhost dashboard.

For unattended qualification on the dashboard machine, `python Tools/SoakVerification/verify.py --help` lists the options for starting a run and verifying its report and released resources. The verifier keeps the evidence local and prints one summary on completion.
