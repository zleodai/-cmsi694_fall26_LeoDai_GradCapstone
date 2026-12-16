# Verify a Windows demo release

A tag identifies the source used for the build. Record the Git commit, Unity version, artifact checksum, workload settings and machine used. Keep operator screenshots and large logs outside Git. Do not distribute databases, game credentials, session tokens or private workspaces.

## Check the repository

On Windows x64, install the .NET 10 SDK, Python 3.12 and Node 24. Run PowerShell in the repository root.

```powershell
.\Tools\Verify.ps1 -IncludeSoakFixture
```

The command runs the solution's discovered .NET tests, then checks the dashboard, editor bridge, streaming process manager, load and soak analysis, comparisons, pipelines and browser logic. It checks the reported assertion counts and fails if a suite is missing, empty, skipped or exits with an error. The optional soak adds a real five-minute hold with synthetic players. It does not require Unity, a logged-in account or a project workspace. Use `-KeepArtifacts` to keep successful logs or `-ScratchRoot` to select an SSD with room for test files. Bridge fixtures use disposable loopback ports and a separate dashboard configuration.

`dotnet test PlaytestOps.slnx -c Release` is a smaller check for migrations, History, profile validation and reuse, storage behavior and path handling. A green result there covers only the discovered test project.

## Check the repository shortcuts

For the release in [windows-demo.json](../Tools/Distribution/windows-demo.json), put its Windows ZIP and matching `.sha256` in `output\releases`. Free ports 5286 and 5287. From PowerShell 7.2 or newer, run

```powershell
$release = Get-Content -Raw .\Tools\Distribution\windows-demo.json | ConvertFrom-Json
.\Tools\Verify-Package.ps1 -Package ".\output\releases\PlaytestOps-$($release.version)-win-x64.zip" -CheckCheckout -CheckLaunchers
```

The checkout check runs the repository shortcuts under a temporary local profile with only Windows tools on PATH. It installs the local ZIP, restarts from cache and checks that a damaged ZIP cannot install into an empty profile. The launcher check runs the shortcuts inside the extracted package. Neither needs an Editor or a Steam account.

When updating the pin, publish the matching release assets first. Verify that the public download matches the SHA-256 of the tested ZIP. Run `Try-Arena.cmd` from a fresh clone with an empty cache and no adjacent ZIP to check the network path too.

## Check a clean extraction

Run the following on a trusted local package with PowerShell 7.2 or newer. The check starts temporary loopback dashboards, verifies that branch endpoints stay disabled in the demo, opens normal mode with its own empty history, relocates the temporary installation and tests rejection of a same-size DLL change. It never starts a game or an Editor. A successful check removes its temporary extraction.

```powershell
.\Tools\Verify-Package.ps1 -Package .\output\releases\PlaytestOps-demo-local-win-x64.zip -CheckLaunchers
```

The launcher check needs ports 5286 and 5287 free. It runs both Windows shortcuts with automatic browser opening disabled, verifies the server process and checks the selected mode. Omit `-CheckLaunchers` for a parallel smoke test on disposable ports.

1. Publish with [the release script](../README.md#verify-and-package-a-release). Use a clean export of the release commit, a separate output directory and a version string. Compare the SHA-256 file with the downloaded ZIP.
2. Extract into a short, writable path on a local SSD. The Unity Windows Mono loader can fail to resolve deeply nested assemblies even when file verification succeeds. The dashboard rejects managed assembly paths of 260 characters or longer.
3. Start **Try-Arena.cmd**. Check that the selected build is PlaytestOps Arena, no pairing or Steam accounts are needed, and normal project history is absent.
4. Exercise a playable host plus one client, then two, then three. For each player, check live video, control on click, movement, Escape and switching. Check Focus, Theater, disconnect/reconnect and Stop. Confirm all players exit. [Live browser procedure](streaming-workspace.md#verify-the-sample-with-unity-players)
5. Run the [passing workload and negative control](performance-analysis.md#reproduce-a-useful-comparison). Check the actual player counts, failed limit, per-player coverage, activity, log errors and cleanup. Exercise an uninterrupted five-minute, two-player soak.
6. Restart. Check that History finds the reports without an Editor, that a saved profile can be applied, and that ordinary mode still opens its separate database.
7. Retain the negative result as evidence. A real Steam check requires separate signed-in accounts and a Steam-enabled build. A working KCP sample or a Sandboxie fixture cannot qualify it. The branch editor can be tested against a fixture. Real branch writes require a dedicated test repository and an explicit decision to enable them.

## Independent operator study

Use the same complete ZIP and a second Windows computer. Give a developer who has not seen the project the quick start and the following task. Observe without prompting. Record each point where they need help.

> Start two players, switch control, then run a small load test. Make the tick-rate requirement deliberately impossible. Find the failed result after restarting, identify which requirement failed and repeat the original workload.

For a time comparison, repeat the **same** schedule and criteria at least three times with manual setup and three times with a saved profile. Alternate the order. Use the same build and machine, and record any disk or CPU contention. A comparison of these two methods measures profile reuse inside PlaytestOps. A comparison against a team's previous Unity workflow must separately time equivalent operations in that workflow.

| Method | Trial | One-time setup | Hands-on time | Total elapsed | Time to first failure | Time to diagnosis | Wrong turns or failed attempts |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Manual settings | 1 | | | | | | |
| Saved profile | 1 | | | | | | |

Report the median and range, including failed attempts. Keep installation time separate from repeat-run time. Report time saved only if measured. Automated browser timing cannot substitute for a human study.
