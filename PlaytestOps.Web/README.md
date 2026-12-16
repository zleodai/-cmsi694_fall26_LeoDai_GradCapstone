# PlaytestOps dashboard

For the playable Windows sample, follow the [repository quick start](../README.md#try-it-on-windows-x64). To run this ASP.NET Core project from source, open PowerShell in the repository root with the .NET 10 SDK installed.

```powershell
.\Start-PlaytestOps.ps1 -Foreground -OpenBrowser
```

The launcher opens [localhost:5286](http://localhost:5286). A new database starts with an empty test list. [Connect a Unity project](../README.md#connect-a-unity-project) to discover tests. The separate `dotnet run --launch-profile http` profile in this directory listens on port 5282.

## Where to look

| Feature | Source | Guide |
| --- | --- | --- |
| Paired Unity Editor, tests and builds | [Bridge](Bridge/) | [Dashboard](../docs/dashboard-guide.md) |
| Browser video, control and sessions | [Streaming](Streaming/) | [Streaming controls](../docs/streaming-workspace.md) |
| Workloads and diagnostics | [Loads](Loads/), [Soaks](Soaks/), [Comparisons](Comparisons/) | [Performance analysis](../docs/performance-analysis.md) |
| Branch automation | [Pipelines](Pipelines/) | [Runner setup](../docs/branch-automation.md) |
| Pages, styling and browser code | [Pages](Pages/), [wwwroot](wwwroot/) | [UI verification](../Tools/UiVerification/README.md) |

## Local storage

The launcher applies EF Core migrations to `App_Data/playtestops.db` under the content root. Pass `-DatabasePath` to isolate an experiment. Arena mode uses its own `demo.db` and keeps branch runners disabled. Git ignores local databases, builds and logs. Back up any data you want to keep before testing a migration.

For schema work, run these commands from `PlaytestOps.Web` with a disposable development database.

```powershell
dotnet tool restore
dotnet ef migrations add YourChange --output-dir Data/Migrations
dotnet ef database update
dotnet ef migrations has-pending-model-changes
```

## Implementation history

The following notes document individual integration milestones. For current requirements and a complete verification run, use the [release checks](../docs/release-verification.md).

### Unity connection (2026-09-27)

`/Editors` creates short-lived pairing codes through a local antiforgery-protected form and displays connection state. Unity authenticates through `/api/editor/pair`, opens `/api/editor/connect` as a WebSocket, and sends complete discovery snapshots. `/api/editor/session` revokes its session on DELETE. The AddUnityCatalog EF migration persists project metadata and stable test identities; repeat discovery preserves statuses/IDs and marks missing cases unavailable.

Dashboard reads refresh automatically while queued/active attempts exist; idle refresh remains manual. No login/register pages were added. Generating pairing codes requires loopback; non-local Unity connections require HTTPS. Paired credentials are in server memory and expire after 12 hours, so server restart requires a new code. Selected dashboard run commands and their results now use the same socket; local-only Unity runs remain local.

Acceptance harness: `../Tools/ConnectionVerification`. Its 21 real HTTP/WebSocket/SQLite checks passed. Live Unity pairing, six-case sync, explicit disconnect, and script-reload reconnection were also verified in 1HourRoguelike.

### Dashboard run bridge (2026-09-27)

`POST /?handler=Run` is an antiforgery-protected localhost form. RunService saves a Queued PlaytestRun; RunMonitor waits for Unity readiness, records Pending/DispatchedAt, then sends `run.request` for one exact case, and commits `run.update` callbacks. Razor displays Queued #N/Starting/Running/Passed/Failed and the latest five attempts with duration, output, and errors. All attempts persist in SQLite through AddPlaytestRuns; discovery never resets them. Active queues refresh every three seconds; idle refresh is manual.

Each project has one active request and a FIFO queue of up to 100 waiting tests. Duplicate live attempts for the same test are rejected. Ownership and increasing revisions reject foreign/out-of-order updates; completed results are immutable. Unity uses a SessionState outbox across domain reloads and replays result updates, never execution requests. RunMonitor only queries during queued/active work: two-minute acknowledgement/offline grace, 30-minute deadline from dispatch. Server restart closes unfinished runs as Interrupted/Failed. These conditions do not stop Unity; inspect the Editor before retrying.

Cancellation, authenticated remote execution, historical report export, and uploading runs started by Unity's local Run button are outside this implementation.

### Connected-Editor test view (2026-10-05)

The main tests page and its refresh/run-response fragments now show only catalog rows whose Unity project currently has an open authenticated Editor WebSocket. Pairing without an open socket is not an active connection. If several Editors are connected, their projects' tests are included; disconnected projects and unlinked placeholders are excluded at the database query, without deleting saved tests or attempts.

With no active connection, the view asks the operator to connect an Editor. A connected project with no synchronized catalog shows a distinct discovery prompt. Refresh after connecting/disconnecting; idle polling remains disabled. Queued/active work keeps the existing three-second refresh alive through brief socket gaps so the view recovers after domain reload/reconnection. Direct `/Runs/{id}` links still open saved historical logs even if their Editor is disconnected.

Verification: 126 HTTP/WebSocket/SQLite checks passed, including active vs paired-only sessions, socket gaps/reconnects, multiple active projects, unlinked exclusions, empty states and preserved catalog/history. No schema change is required for this view filter.

### Read-only project source browser (2026-10-05)

Open **Scripts** in the dashboard navigation (`/Scripts`). It lists saved C# files from one currently connected Unity Editor and reads a selected file on demand. Search filters filenames/paths. The viewer labels saved working-copy content, shows byte count, UTC modification/read times and SHA-256, and HTML-encodes code. It is not an editor and does not fetch committed repository revisions.

Default author folders are `Assets/Scripts` and `Assets/Tests`. Configure explicit Assets subfolders in **Tools > PlaytestOps > Open PlaytestOps > Read-only source folders**, then select **Save source folders**. This explicit action writes only `ProjectSettings/PlaytestOpsSource.json`; browsing never writes project files. An empty folder list disables access. Package/Library/engine, vendor/plugin, sample/tutorial/template/example and generated folders are excluded. Folder declarations establish the intended ownership boundary; automatic filters cannot prove authorship of code copied into an allowed folder.

Source browsing requires a loopback caller and localhost/loopback Host header. Responses are no-store; source is neither persisted to SQLite nor logged. There is no idle scan or browser polling. The existing Editor socket carries typed list/read requests; `IProjectSourceProvider` isolates that working-copy transport from committed-revision providers. UVCS metadata inspection now has a separate Version control page. Viewing source at repository revisions, update/pull/check-in, source editing, unsaved IDE buffers, and remote source access are not implemented.

Bounds: 16 author folders, 512-character canonical paths, 1,000 listed files, 20,000 scanned entries, 128 KiB per UTF-8 source file and 1 MiB source response. Oversized files are labeled but not read; clipped catalogs are explicit. Symlinks/junctions, traversal, binary/NUL text and invalid UTF-8 are refused. One request per project/four globally, with a 10-second deadline. Import/compilation/test activity returns a retry prompt. Disconnects/replaced sockets cancel pending reads; source is not replayed after reload.

Verification: see [the source verification harness](../Tools/SourceVerification/README.md). The original connection/run/log harness remains at 126 passing checks. At the initial source-browser checkpoint, PlaytestOps Test had no eligible scripts under its default roots; imported package smoke tests and tutorial scripts were intentionally not shown. No schema migration is needed.

### Read-only Unity Version Control (2026-10-07)

Open **Version control** (`/VersionControl`) and select a currently connected Unity Editor. The page displays its workspace, repository, selector, loaded/head changesets, **Pending changes**, **Incoming changesets**, and **Changeset history**. Initial navigation and **Refresh UVCS** request a new snapshot; there is no idle polling. Choose **Entire repository** or **Current branch** history, then use **Older changesets** / **Newer changesets** to page through up to 50 entries at a time. Each navigation is a fresh read, so new check-ins can shift offset-based pages.

Use the [Editor package in this checkout](../UnityPackages/com.playtestops.editor/README.md) on a Windows Editor host with a configured UVCS CLI. The adapter accepts only `PlasticSCM5/client/cm.exe` beneath the standard Program Files or Program Files (x86) directory, refuses symlinks/junctions, and does not search PATH or execute a client from the project. Sign in through the UVCS client under the same OS account as Unity. Existing UVCS credentials stay on that host; the dashboard never requests or receives passwords or tokens. The backend obtains workspace data through the paired Editor rather than assuming access to its filesystem.

Pending changes are saved, uncommitted workspace files, including relevant `.meta` files; they are not pending commits. Unsaved Unity edits and draft check-in comments are excluded. Incoming is supported only for a regular, static workspace tracking a branch: the adapter verifies that the loaded changeset is an ancestor of the head and returns only that branch's changesets in the interval. Equal loaded/head revisions produce a successful empty incoming list. Pinned selectors, partial/Gluon or dynamic workspaces, and unverified ancestry show an unsupported/unavailable comparison. This is not a merge-conflict preview or an incoming-file diff. Other branches' entries in repository history do not automatically count as incoming.

The page requires both a loopback caller and localhost/loopback Host header and sends no-store responses. Typed `vcs.snapshot` / `vcs.snapshot.result` messages use a GUID request ID bound to the exact Editor session/socket. `IProjectVersionControlProvider` keeps the read-only provider separate from source browsing and test execution. No UVCS metadata enters SQLite, logs, SessionState, or the run outbox, and no schema migration is needed. Refresh never checks in, updates, pulls, merges, switches branches, or edits project files. Local status and remote-query failures remain separate: offline/authentication failure means unavailable, not zero changes. A workspace or selector change during collection invalidates the snapshot.

Bounds: one refresh per project/four globally; up to 2,000 pending entries, 200 incoming changesets, and 50 history entries per page; history offsets 0–100,000; and a 1 MiB snapshot envelope. Byte budgets can truncate pending/incoming lists before their count limits, with a visible warning. History comments can be clipped to 1,024 characters and incoming comments to 4,096. Each CLI command is limited to 12 seconds, 4 MiB stdout, and 64 KiB stderr; snapshot collection has a 25-second aggregate deadline and the backend waits at most 30 seconds. Commands run off Unity's main thread with no shell and an exact read-only allowlist. Disconnect, reload, exit, or new import/compilation/test/PlayMode activity cancels the Editor read and its owned CLI process. Replies are not replayed onto a replacement connection, and errors use fixed safe messages rather than raw CLI output.

Verification: web and verifier builds completed with zero warnings/errors; 55 pure-reader and 110 isolated HTTP/WebSocket checks passed, alongside the existing 104 source and 126 connection/run/log checks. Fifteen synthetic browser checks covered positive incoming data, paging, escaped metadata, both themes, and a narrow mobile viewport. Live Unity 1HourRoguelike compiled package 0.3.0 and returned 1,334 pending entries, eight history entries, and loaded/head changeset 7 with no incoming changesets. The feature-branch service uses `http://localhost:5283` with its own database; the existing service on 5282 is untouched. See [UVCS verification](../Tools/VersionControlVerification/README.md) for the isolated harness and evidence boundaries.

### Full playtest logs (2026-10-04)

Dashboard-owned runs now capture Unity debug messages, warnings, errors, assertions and exceptions with UTC timestamps, capture sequence and stack traces. The authenticated `run.update` snapshot carries these logs; SQLite saves them with the run result through `AddRunLogs`. Older clients and older attempts retain their existing framework output. Severity is independent of pass/fail: an expected `Debug.LogError` can belong to a passing test.

Select **View full logs** beside a latest or previous attempt to open `/Runs/{id}`. The page shows all retained entries, severity filters, expandable stack traces, result details and Unity Test Framework output. It refreshes every three seconds only while that attempt is queued/active. Idle runs remain manual; main-dashboard queries omit the structured log payload.

Capture is scoped from PlaytestOps execution intent through its final run callback, including fixture/runner messages during that interval. It is not a dump of the entire Editor console and does not upload runs started outside the dashboard. Threaded callbacks enqueue managed data; main-thread snapshots flush at most every 0.5 seconds and at lifecycle/domain-reload boundaries. Existing SessionState outbox replay preserves snapshots during reload/reconnect.

Safety limits per attempt: 1000 entries, 192000 combined message/stack characters, 16000 characters per field. Clipped fields and omitted entries set an explicit incomplete-capture warning; dropped-entry count is shown. A hard Editor/process crash can lose unsent messages. Logs may contain sensitive project output: read pages still have no account authentication, so keep the service local until access control is implemented.

The package's **Connection Log Smoke Tests** sample contains exactly two passing transport placeholders, one EditMode and one PlayMode. They intentionally emit warning/error messages with `LogAssert.Expect`; these are not gameplay or ML-agent qualification tests.

Run-bridge verification (2026-09-27): 64 real HTTP/WebSocket/SQLite checks passed, including FIFO positions, duplicate clicks, readiness ownership, failure continuation, unavailable queued cases, reconnects, and idle polling removal. Four dashboard-triggered Unity smoke cases were verified against both SQLite and single-case NUnit XML, including a parameterized case, an intentional failure, and PlayMode domain reloads. Seven Unity tests remained in the dashboard at that checkpoint. Run history survived a server restart. Desktop and 390px mobile browser layouts were checked. The log-capture checkpoint passed 107 checks; both Connection Log Smoke Tests were also verified in the live PlaytestOps Test Editor, and desktop/mobile full-log pages were inspected. Connected-Editor filtering extends the current harness to 126 passing checks.

### Dark theme and C# highlighting (2026-10-05)

Dark is the default across Tests, Editors, Scripts, Version control, and run logs, including with JavaScript disabled. The shared **Dark / Light** toggle saves `playtestops.theme` in localStorage and applies it before styles load; Bootstrap and native controls follow the same theme. If storage is blocked, dark remains the startup default and the toggle still works for the current page. Focus indicators, statuses, log severities, fields, and source panels have matching dark/light colors.

Only `/Scripts` loads the highlighting stylesheet and enhancement. Locally pinned Prism **1.30.0** core, C-like, and explicit C# grammar run in a same-origin Worker; there is no language autodetection, CDN request, source upload, formatting, or editing. The existing source-reading protocol and SQLite schema are unchanged.

Highlighting replaces plain text only after inert parsing accepts text and token-class spans and verifies exact equality with the original DOM text. Carriage returns are encoded before parsing so existing CR/CRLF text survives enhancement. Bounds are 128 KiB input, 1 MiB expanded output, 10,000 DOM nodes, depth 64, four code panels, and a 2.5-second Worker deadline. Missing assets, unsupported/blocked Workers, timeouts, invalid markup, oversized output, or changed text leave the readable plain source intact. Prism normalizes non-breaking spaces (NBSP), so affected files intentionally stay plain. This is a rendered-DOM text guarantee, not a byte-round-trip/download guarantee; saved-file byte count and SHA-256 remain separate metadata.

Verification: web build completed with zero warnings/errors; 14 theme, 29 Worker, 25 isolated-browser, 104 source-browser, and 126 connection/run/log checks passed. Computed syntax-token contrast minima were 6.70:1 dark and 4.76:1 light. Populated-code checks used the isolated SourceVerification preview fixture, not imported scripts or live gameplay. See the [UI verification guide](../Tools/UiVerification/README.md) for reproduction.

The update was then applied to the live localhost dashboard with original-file backups, without changing the database or Unity package/project code. PlaytestOps Test was re-paired after restart and remained connected/idle. Twenty additional live browser checks passed across both themes: two active-project test rows, Editors connection, the accurate empty Scripts state, persisted historical debug/warning/error logs, local asset availability, preference persistence/navigation and 390px log-page overflow. Live log badge contrast minima were 8.05:1 dark and 6.48:1 light. No new Unity test execution, gameplay or ML-agent qualification was performed for this UI-only update.

#### Responsive code wrapping (2026-10-05)

The code viewer now uses whitespace-preserving soft wrapping at the current panel width. Long identifiers/strings can break within the panel, and window resizing reflows visual lines automatically; no resize JavaScript, source formatting, or inserted line breaks are used. The existing maximum dashboard width still applies. Eighteen live browser checks passed using `Assets/Scripts/Services/Effects/BigHitEffect.cs`, now present in PlaytestOps Test: 1280/900/390px and back, no horizontal overflow, increased/decreased visual line height, exact source/token preservation, both themes, and a page-local long-token/indentation probe. CSS was updated without restarting the backend or Unity. See [browser verification](../Tools/UiVerification/README.md).
