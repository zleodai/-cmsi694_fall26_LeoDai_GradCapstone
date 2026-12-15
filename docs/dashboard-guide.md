# Using the PlaytestOps dashboard

For a first run, open **Try-Arena.cmd** from the extracted Windows ZIP. Choose **Start streams** to try two local players without connecting an Editor. Choose **PlaytestOps.cmd** when working on your own project. To work from source, follow the steps below.

## Start and stop the dashboard

1. On Windows, install the .NET 10 SDK. Run `dotnet --list-sdks` in PowerShell and look for a 10.x entry. Use a Unity 6000.6+ Editor with the Windows build module for the Unity workflows below.
2. From the directory containing `Start-PlaytestOps.ps1`, run `.\Start-PlaytestOps.ps1 -Foreground`. The first start builds the application and creates its local SQLite database. Open [localhost:5286](http://localhost:5286).
3. Press **Ctrl+C** in that terminal to stop the dashboard. Closing a browser tab only closes the viewer. Finish or cancel active sessions in their own dashboard pages before shutting down.

If another application occupies the port, run `.\Start-PlaytestOps.ps1 -Foreground -Port 5290` and use `http://localhost:5290` in both the browser and Unity. For background operation, omit `-Foreground`. The launcher returns the server's process ID and log paths. To stop that instance from the same PowerShell session:

```powershell
$dashboard = .\Start-PlaytestOps.ps1
# After your session has finished:
Stop-Process -Id $dashboard.ProcessId
```

The launch script keeps history in `PlaytestOps.Web/App_Data/playtestops.db`. Restart from the same checkout to see those records. If you switch checkouts, stop the old dashboard, then run the new launcher with `-DatabasePath 'C:\previous-checkout\PlaytestOps.Web\App_Data\playtestops.db'` to reopen the same history. Build records still refer to the original player files.

Press **Ctrl+K** to jump to a page. The navigation is grouped by task. **Project** has Editors, Scripts, and Version control. **Build & release** has Build settings, Builds, and Automations. **Workspace** has Tests, Streaming and History. **Performance** has Load tests, Soak tests and Compare runs. On a phone or a narrow window, open **Menu** to switch pages.

## Pair Unity and run a test

1. In Unity's Package Manager, select **Install package from disk** and open `UnityPackages/com.playtestops.editor/package.json` from this checkout. Let Unity finish compiling.
2. On the dashboard machine, open [Editors](http://localhost:5286/Editors) and choose **Generate pairing code**. Copy the dashboard address and single-use code from this page. In Unity, open **Tools → PlaytestOps → Open PlaytestOps** and choose **Connect to PlaytestOps** after entering both values. Unity remembers the last successful address.
3. Open [Tests](http://localhost:5286/) and choose **Queue test** for a discovered case. Expand **Latest attempt**, then follow **View full logs** to inspect the verdict and assertion. If the catalog is empty, use **Discover / refresh tests** in the Unity panel, then **Refresh tests** in the dashboard.
4. To switch projects, disconnect the current Editor on **Editors**, then pair the other project. Browser tabs share one Editor connection.

**Scripts** shows authored source for the connected project. **Version control** lets you inspect its Unity Version Control history. For automated changeset-triggered work, use **Automations**.

## Build a player and choose a workload

Open **Build settings** to check the active Windows profile and its scenes. Save any edits while the Editor is idle. Open **Builds** to start the player build. In **Build history**, choose **View build details**. Under **Playtest this build**, choose **Open Streaming**, **Open Load tests**, or **Open Soak tests**. The destination selects that exact build. Which actions appear depends on its runtime files and supported workloads.

You can open a saved build or report after disconnecting the Editor. If someone moves or removes the player files, the build record can still show its past result. Open **Builds** to choose another artifact or reconnect the Editor to create a replacement.

| What you want to learn | Where to go | What to do |
| --- | --- | --- |
| What does each player see? | **Streaming** | Select a successful, streaming-capable Windows build, set the player count and start. Click a view to control its player. Press **Esc** to release it. Stop the session when done. |
| How does a match behave as players join? | **Load tests** | Select a build with the game's load adapter. Choose increasing totals such as 4, 8, 16 and 32. Each total includes the host. After the run, compare connected, sustained and passing counts with game RTT, server-accepted inputs and cleanup. |
| What changes while a match stays open? | **Soak tests** | Select a soak-capable build, player count, duration and seed. Open its report, pick a player and inspect a point on the timeline alongside that player's logs. |
| Did a newer build regress? | **Playtest → Compare runs** | Pick finished, sampled runs from the same project and scenario. Set the baseline, select the candidate and compare the overlapping time window. |

In **Streaming**, capture dimensions and the input-to-video marker are under **Capture settings**. If **Start streams** is unavailable, read the reason in session setup. In Steam multiplayer, select one ready sandbox per joining client. If there is already a session, use its viewer or stop it before starting another.

To read a finished load test, open its run from history. **Highest connected** counts players who joined, **Highest sustained** shows how many held the stage, and **Highest passing** also requires the configured limits to pass. To investigate a soak, select **Host** or a client, move the playhead to a spike, and inspect that player's measurements and logs at the same point.

**Prepare a multiplayer build.** Install `UnityPackages/com.playtestops.runtime/package.json` from the same checkout and rebuild. For the PlaytestOps Test arena, import the matching load/soak samples from Package Manager and include the lobby and gameplay scenes. Another game needs its own supported workload adapter. For visible streaming, enable the Unity Input System and build a Windows x64 player with graphics. For Steam, sign into the host Steam client and a separate account in each selected Sandboxie box. Local KCP works without a Steam account.

[Runtime package and game integration](../UnityPackages/com.playtestops.runtime/README.md) · [KCP latency controls](latency-inducer.md) · [Load test configuration](load-testing.md) · [Steam setup](steam-streaming.md)

## Repeat a workload and find its result

1. On **Load tests** or **Soak tests**, enter the schedule, seed, graphics mode and limits. Expand **Save these settings as a profile**. Use a descriptive name like **KCP smoke (4 to 8)**. Saving a profile does not launch a player.
2. For the next build, select that profile and choose **Apply**. Review the settings before starting. The build and the request ID are selected separately each time.
3. Open **History**. Filter by activity, result or Pacific date. You can search for a project, test name, build reference, run ID or part of the displayed message. Open a result for details, even with the Editor closed.
4. In a branch rule, add a **Build** step before a load or soak step and choose a saved profile. The rule keeps a copy of the workload. Deleting or recreating the library entry cannot change a queued or saved rule. Edit the rule to choose a replacement.

See [how to interpret performance reports](performance-analysis.md).

## Automate a branch workflow

Open **Build & release → Automations**. If the dashboard has no configured runner, expand the configuration example under **Set up a test runner**. Create a dedicated game workspace, fill in its paths and branches in the dashboard configuration, then restart the dashboard. Once the runner appears, create the **Staging** rule first so it is watching before **Main** promotes into it.

| Watch this game branch | Run these steps in order |
| --- | --- |
| Main | Run existing Edit Mode and Play Mode tests, then promote the passing change to Staging. |
| Staging | Build the game, run a load test, run a two-player ten-minute soak, then promote to Prod. |

Check in a new game change on Main. Open the resulting run to see which steps passed, failed or were skipped. The release branch receives the change only after the configured checks pass. [Runner configuration and rule setup](branch-automation.md)

## If an action is unavailable

| Symptom | Next check |
| --- | --- |
| The dashboard opens but shows no live project | Open **Editors**, use the same origin and port in Unity, and pair again after a server restart. |
| A build is listed but cannot stream or run a workload | Open its build record, check the executable and capability information, then rebuild with the required runtime or adapter. |
| Steam clients cannot start | Check each selected Sandboxie box has a running Steam client with a different signed-in account. |
| Automation rules cannot be created | Confirm a registered runner binding for the game's repository and branches, then restart the host after changing configuration. |
| History opens on another device but actions are disabled | Use the loopback dashboard on the machine hosting the Editor and builds for local operations. |
