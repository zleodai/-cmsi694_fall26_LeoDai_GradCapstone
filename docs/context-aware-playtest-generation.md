# Generate a playtest from project and scene context

Design handoff for [LDAI-21](https://awsomeleodai.atlassian.net/browse/LDAI-21), prepared during the Sprint 5 review on November 29, 2026. The generator and its acceptance fixtures remain to be implemented.

## Inputs available today

The dashboard can list and read permitted source files from the selected project. The Editor reader returns the path, contents and SHA-256 and bounds the file count and size. Windows build settings identify the configured scenes. Ground a first generator in these existing inputs and add a read-only Editor query for objects, components and relevant serialized values in one operator-selected scene. [Source service](../PlaytestOps.Web/Bridge/SourceService.cs) · [Editor source reader](../UnityPackages/com.playtestops.editor/Editor/Source/SourceReader.cs) · [Build configuration](../UnityPackages/com.playtestops.editor/Editor/BuildAutomation/WindowsBuildConfiguration.cs)

## Proposed first scenario

1. Ask the operator for a scene, an object and an observable outcome. For the acceptance fixture, use a score component whose public method adds one point and whose public property exposes the total. Include an instance on a named object with a known starting score.
2. Read the selected scene's GUID, the object's hierarchy path, the component type and the value relevant to the expectation. Read its allowed source file and the target test assembly. Record the selected project, file hashes and a fingerprint of the scene inputs alongside the proposed test. Show the operator exactly which method, property and object will be used.
3. Generate a Play Mode test that loads the fixture scene, resolves the component, invokes the actual public method once and asserts the expected score. Preview source, assembly and assertion. Recheck the recorded context before handing the approved file to the Editor authoring flow. Use Unity's catalog and dashboard run path for the result. [Unity test catalog](../UnityPackages/com.playtestops.editor/Editor/Testing/TestCatalog.cs) · [Run service](../PlaytestOps.Web/Bridge/RunService.cs)

## Acceptance run

- Generate, import, compile, discover and run the fixture test. Retain the context snapshot, generated asset path, compiler result and test result. In a disposable copy, deliberately change the fixture behavior to add two points and verify the same test fails at the score assertion.
- Rename the target method and regenerate. Verify the generated call matches the new source. Remove the scene component or create an ambiguous object match and confirm the dashboard identifies the missing or ambiguous input before writing.
- Edit an input after preview, exceed a source limit, or request source outside a permitted root. Require refreshed context or a narrower selection. A compile error, missing catalog entry or missing run result must identify the failed step and leave the run unverified.
