# Run a Unity game through Main, Staging and Prod

The **Automations** page schedules work when a new Unity Version Control changeset arrives on a watched branch. It runs Unity Test Framework tests and builds in a dedicated game workspace on the dashboard machine. Use a Windows runner with a licensed Unity Editor, the UVCS command-line client, and access to the game's repository. Keep the dedicated workspace closed in interactive Unity while batch jobs use it.

## Register a runner

Configure `Pipelines:Bindings` in the dashboard's host configuration, then restart the dashboard. Each entry identifies the game, the trusted runner workspace, Unity executable, and the UVCS branches that can participate. The following example uses a local qualification repository. Substitute your own repository, project ID, workspace and installed Editor.

```json
{
  "Pipelines": {
    "Bindings": [
      {
        "Id": "arena-runner",
        "ProjectId": "ab2151ade0004df3a6c700007f000001",
        "Repository": "ArenaGame@localhost:8084",
        "Workspace": "D:\\PlaytestRunners\\ArenaGame",
        "UnityExe": "C:\\Program Files\\Unity\\Hub\\Editor\\6000.6.0f1\\Editor\\Unity.exe",
        "Branches": ["/main", "/main/staging", "/main/prod"]
      }
    ]
  }
}
```

Copy the game's 32-character `projectId` from `ProjectSettings/PlaytestOps.json` and use the full branch names from UVCS. Create the downstream branches from the same initial game revision for a first run. Check in the project's authored assets, package versions and Unity settings. Use a revision of the PlaytestOps Editor package with the pipeline build entry point and a Windows build configuration with the game's multiplayer scenes enabled. For PlaytestOps Test, include the KCP arena load and soak adapters in that build. If an installed Unity package writes a required project-root file on startup, such as the fixture's `steam_appid.txt`, check it into the game repository so a clean runner can reproduce it.

The build runs in a disposable copy of the tested project. Embed local packages in `Packages/` or reference them with `file:` paths inside the versioned project. This lets the runner reproduce the package sources and keeps Unity's build-time edits to tracked settings out of the watched workspace.

## Configure the two rules

Open **Automations** on the dashboard machine. Create the Staging rule first so it is watching before Main can promote.

| Rule | Trigger branch | Steps in order |
| --- | --- | --- |
| Staging qualification | `/main/staging` | Build a Windows player. Run a headless load with 4 then 8 total players. Run a two-player soak for **10 minutes**. Promote to `/main/prod`. |
| Main checks | `/main` | Run Edit Mode tests. Run Play Mode tests. Promote to `/main/staging`. |

For each Unity test step, enter a Unity Test Framework filter, such as the full name of an existing test. The gate requires at least one matching test and a passing result for every case. Open the step's NUnit XML to see which tests actually ran. To gate on code style, add **Style** and configure `trim_trailing_whitespace` or `insert_final_newline` in the game's `.editorconfig`. The report lists violations in authored C# files. A missing applicable rule also fails the step.

Enable both rules, then check in a new change to Main. From the run history, open the Main run, inspect the tests, and follow the resulting Staging changeset. The Staging run builds its revision and passes that build to both multiplayer checks. Open the load and soak reports to inspect the active players, errors, and measurements. The final promotion records the Prod changeset.

The initial cursor begins at the branch head when you first enable a rule. An existing changeset does not itself initiate a fresh qualification. A failed required step blocks downstream steps. Fix the failure in the game, check in a new revision, and follow its new run.

A promotion uses the tested source revision and the destination revision the run observed. If somebody changes the destination during testing, review the new changeset and submit a fresh candidate. The run history retains the refusal and its reason.

## Verify a completed qualification

From the repository root, run the read-only verifier below against the dashboard and the same UVCS repository. Supply the two completed pipeline run IDs and a new output filename. For different branch names or load targets, see `--help`.

```powershell
python Tools/BranchPipelineVerification/verify_chain.py --url http://localhost:5286 --workspace "D:\PlaytestRunners\ArenaGame" --repository ArenaGame@localhost:8084 --main-run MAIN_RUN_ID --staging-run STAGING_RUN_ID --out verified-chain.json
```

The verifier reads both Unity XML test results, follows the exact build ID into both multiplayer reports, checks ten measured soak minutes and zero player errors, and compares the promoted changesets' contents through UVCS.
