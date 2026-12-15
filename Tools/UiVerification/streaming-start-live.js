async (page) => {
    if (new URL(page.url()).origin !== "http://localhost:5286") throw new Error("Only the isolated streaming fixture dashboard is allowed");
    const response = await page.request.get("http://localhost:5286/api/streaming/state");
    const state = await response.json();
    if (state.session && !state.session.exited) throw new Error("An active session already exists; inspect it before starting another");
    const build = state.builds.find(item => item.projectName === "PlaytestOps Streaming Probe" && item.streamingCapable);
    if (!build) throw new Error("No approved streaming fixture build is available");
    await page.getByLabel("Successful build", { exact: true }).selectOption(build.buildId);
    if (!await page.locator("#streaming-capture").evaluate(panel => panel.open))
        await page.locator("#streaming-capture summary").click();
    await page.getByLabel("Capture width", { exact: true }).fill("1280");
    await page.getByLabel("Capture height", { exact: true }).fill("720");
    await page.locator("#streaming-diagnostics").check();
    await page.locator("#streaming-start").click();
    await page.locator("#streaming-session").waitFor();
    return { buildId: build.buildId, requestedWidth: 1280, requestedHeight: 720, diagnostics: true,
        summary: await page.locator("#streaming-session-summary").innerText() };
}
