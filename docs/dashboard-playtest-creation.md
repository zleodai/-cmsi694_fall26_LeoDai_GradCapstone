# Create a playtest from the dashboard

Design handoff for [LDAI-18](https://awsomeleodai.atlassian.net/browse/LDAI-18), prepared during the Sprint 5 review on November 29, 2026. Implementation and acceptance testing are outstanding.

## Where the change belongs

Today the Tests page accepts an existing catalog test ID and asks the run service to queue it. Unity supplies the catalog, including each test's mode and unique name. Creating a test needs an earlier step that delivers a new source file to the intended Editor and waits for Unity to discover it. [Tests page](../PlaytestOps.Web/Pages/Index.cshtml.cs) · [Run service](../PlaytestOps.Web/Bridge/RunService.cs) · [Unity test catalog](../UnityPackages/com.playtestops.editor/Editor/Testing/TestCatalog.cs)

## Proposed operator workflow

1. On **Tests**, choose a connected Editor, give the test a name, select Edit Mode or Play Mode and describe its observable pass condition. Preview the proposed C# file, destination and target test assembly before choosing **Create**. A known-good template is enough to verify this story independently of context-aware generation.
2. Send a dedicated create request to the selected Editor. Bind the request to its project and editor identity, and assign a request ID before writing. The Editor should resolve the destination under a project test folder with a suitable existing test assembly, reject an occupied path and record the new asset path. On a repeated request, return the original result. [Editor connection](../UnityPackages/com.playtestops.editor/Editor/Connection/EditorConnection.cs)
3. Keep the request available across asset import, compilation and domain reload. After reconnection, match the discovered test by project, mode and unique name. Use its catalog ID to queue the first run. Show the asset path and separate outcomes for compilation, discovery and execution. [Dashboard catalog sync](../PlaytestOps.Web/Bridge/CatalogService.cs)

## Acceptance run

- Connect two Editors. Create a Play Mode test in the selected project, and confirm that only its test assembly receives a file. After compilation, select the discovered test on the dashboard, run it and inspect a passing assertion. Repeat for Edit Mode in a suitable assembly.
- Disconnect the selected Editor before creation or switch the active Editor during compilation. Show the original request's state and preserve its target. Reconnecting and retrying must produce one file and one requested run.
- Exercise an existing filename, missing test assembly, compiler error, undiscovered test and failing assertion. Preserve existing files. Identify the failed step and surface the associated path, compiler diagnostic or test result.
