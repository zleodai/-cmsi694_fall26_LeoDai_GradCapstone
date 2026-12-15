// Opt-in Playwright CLI run-code script for the local -Demo dashboard only.
// This launches Unity players and stops the same group at the end of the check.
// See Docs/streaming-workspace.md. Never run against a shared development instance.
async (page) => {
    const url = new URL(page.url());
    const buildId = url.searchParams.get("buildId"), count = Number(url.searchParams.get("players"));
    if (!["localhost", "127.0.0.1", "[::1]"].includes(url.hostname) || url.pathname !== "/Streaming" ||
        !/^[0-9a-f]{32}$/i.test(buildId || "") || ![2, 3, 4].includes(count))
        throw new Error("Open the local Arena demo link with its buildId and players=2, 3 or 4.");

    const id = name => page.locator("#streaming-" + name);
    const read = () => page.evaluate(async id => {
        const response = await fetch("/api/streaming/state?buildId=" + encodeURIComponent(id));
        if (!response.ok) throw new Error("Cannot inspect current players.");
        return response.json();
    }, buildId);
    const state = await read();
    if (!state.builds.some(build => build.buildId === buildId && build.projectName === "PlaytestOps Arena" &&
        build.streamingCapable && build.supportsArenaKcp && !build.supportsArenaSteam))
        throw new Error("The requested build is not the KCP-only PlaytestOps Arena sample.");
    if (state.sessions.some(s => !s.exited)) throw new Error("A previous session is still active.");

    await page.waitForFunction(() => !document.getElementById("streaming-start").disabled);
    if (await id("build").inputValue() !== buildId || Number(await id("instance-count").inputValue()) !== count)
        throw new Error("The requested build and player count were not preselected.");
    if (!await id("capture").evaluate(panel => panel.open)) await id("capture").locator("summary").click();
    await page.locator("[data-capture='960,540']").click();
    await id("diagnostics").check();
    const [response] = await Promise.all([
        page.waitForResponse(r => r.url() === url.origin + "/api/streaming/start" && r.request().method() === "POST", { timeout: 90000 }),
        id("start").click()
    ]);
    const started = await response.json();
    if (!response.ok()) throw new Error(started.error || "Start failed.");
    if (!started.groupId || started.buildId !== buildId || started.launchProfile !== "arena-kcp")
        throw new Error("The launch did not return the expected KCP group. Inspect the dashboard.");
    const groupId = started.groupId;
    const results = [];
    const screen = name => page.screenshot({ path: "output/playwright/arena-" + count + "-" + name + ".png", animations: "disabled" });
    try {
        await page.waitForFunction(n =>
            document.querySelectorAll(".streaming-tile[data-ready=true][data-video=true]").length === n &&
            !document.getElementById("streaming-latency-apply").disabled, count, { timeout: 90000 });
        const live = await read();
        if (live.sessions.length !== count || !live.sessions.every(s => s.groupId === groupId && s.gameReady && s.diagnostics))
            throw new Error("The selected Arena players are not all game-ready with diagnostics.");
        await screen("grid");

        // Observe only our synthetic W events, retaining no lease or token data.
        // The dashboard's own input code still sends and acknowledges all packets.
        await page.evaluate(() => {
            const send = RTCDataChannel.prototype.send;
            window.arenaKeyProbe = { edges: [], restore() { RTCDataChannel.prototype.send = send; } };
            RTCDataChannel.prototype.send = function (data) {
                const result = send.call(this, data);
                if (this.label === "playtestops-input" && typeof data === "string") {
                    const packet = JSON.parse(data);
                    if (packet.type === "input" && packet.kind === "key" && packet.code === "KeyW")
                        window.arenaKeyProbe.edges.push({ id: packet.instanceId, seq: packet.seq, down: packet.down });
                }
                return result;
            };
        });
        for (const player of live.sessions) {
            const instance = player.instanceId;
            const video = page.locator(".streaming-tile").nth(player.index).locator("video");
            if (await video.getAttribute("data-instance-id") !== instance) throw new Error("Tile order does not match player identity.");
            await video.click();
            await page.waitForFunction(id => window.playtestopsStreaming.controlledInstanceId === id, instance);
            await page.keyboard.down("w");
            await page.waitForTimeout(450);
            await page.keyboard.up("w");
            const edges = await page.evaluate(() => window.arenaKeyProbe.edges.splice(0));
            if (edges.length !== 2 || edges.some(edge => edge.id !== instance) || !edges[0].down || edges[1].down)
                throw new Error("Expected exactly one W down and up for " + player.label);
            await page.waitForFunction(({ id, seq }) => window.playtestopsStreaming.tiles.some(tile =>
                tile.instanceId === id && tile.controlActive && tile.input?.lastAckedSeq >= seq),
                { id: instance, seq: edges[1].seq }, { timeout: 5000 });
            await page.waitForTimeout(400);
            const proof = await page.evaluate(id => window.playtestopsStreaming.tiles.find(tile => tile.instanceId === id), instance);
            if (proof.groupId !== groupId || proof.input.ackGaps || proof.input.ackRejectedCount || proof.input.runtimeErrorCount ||
                !proof.video.width || proof.viewer.dataChannelState !== "open")
                throw new Error("Input acknowledgement or playback failure for " + player.label);
            results.push({ player: player.label, instance, edges, ackedThrough: proof.input.lastAckedSeq,
                video: [proof.video.width, proof.video.height], pointerLocked: proof.mouseLocked,
                latestInputRttMs: proof.input.latestRttMs, markerSamplesMs: proof.input.frameSamples.map(sample => sample.ms) });
            await page.keyboard.press("Escape");
            await page.waitForFunction(() => !window.playtestopsStreaming.controlledInstanceId && !window.playtestopsStreaming.switchingControl);
        }
        await id("focus").click();
        await id("theater").click();
        await screen("focus");
        await page.keyboard.press("Escape");
        await id("metrics").click();
        await screen("metrics");
    } finally {
        await page.keyboard.up("w").catch(() => {});
        await page.evaluate(() => {
            window.arenaKeyProbe?.restore();
            delete window.arenaKeyProbe;
        });
        const active = (await read()).sessions.filter(s => !s.exited);
        if (active.length && active.every(s => s.groupId === groupId && s.buildId === buildId)) {
            await id("stop").click();
            await id("setup").waitFor({ timeout: 25000 });
        }
    }
    const final = await read();
    if (final.sessions.some(s => s.groupId === groupId && !s.exited)) throw new Error("Some Arena players are still running.");
    return { buildId, groupId, players: results, stopped: true };
}
