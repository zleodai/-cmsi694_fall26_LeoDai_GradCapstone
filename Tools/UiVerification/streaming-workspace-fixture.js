// Run with the Playwright CLI from a disposable local PlaytestOps dashboard.
// The page and its production scripts are real. API responses, signaling, and the
// game are fixtures. Four local WebRTC connections carry canvas video and input.
// No native binaries are started and no dashboard state is changed.
async (page) => {
    const { origin, hostname } = new URL(page.url());
    if (!["localhost", "127.0.0.1", "[::1]"].includes(hostname)) throw new Error("Use a local dashboard.");
    const view = await page.context().newPage();
    const checks = [], errors = [], starts = [];
    const check = (ok, name) => {
        if (!ok) throw new Error(name);
        checks.push(name);
    };
    const id = name => view.locator("#streaming-" + name);
    const screen = name => view.screenshot({ path: "output/playwright/streaming-" + name + ".png", fullPage: true, animations: "disabled" });
    const fits = async name => check(await view.evaluate(() =>
        document.documentElement.scrollWidth <= innerWidth + 1 &&
        document.querySelector(".streaming-session-actions").getBoundingClientRect().top -
            document.querySelector(".streaming-title-line").getBoundingClientRect().bottom < 110 &&
        [...document.querySelectorAll(".streaming-stage")].every(s =>
            !s.offsetParent || (s.clientHeight >= 120 && s.getBoundingClientRect().right <= innerWidth + 1))), name);
    const builds = [
        { buildId: "fixture-a", projectName: "WebRTC fixture", streamingCapable: true, supportsArenaKcp: true, supportsArenaSteam: true },
        { buildId: "fixture-b", projectName: "Single player fixture", streamingCapable: true, supportsArenaKcp: false, supportsArenaSteam: false }
    ];
    const state = { builds, sessions: [] };
    let steamReady = false, stateUnavailable = false;
    view.setDefaultTimeout(10000);
    view.on("pageerror", error => errors.push(error.message));
    try {
        await view.route("**/api/streaming/**", async route => {
            const request = route.request();
            const url = new URL(request.url());
            if (url.origin !== origin) return route.abort();
            const path = url.pathname;
            const json = data => route.fulfill({ json: data });
            if (path.endsWith("/state")) return stateUnavailable
                ? route.fulfill({ status: 503, json: { error: "Runner temporarily unavailable." } })
                : json(state);
            if (path.endsWith("/steam-environments")) return json({
                available: steamReady, reason: steamReady ? "" : "Sign in to Steam in the sandbox.",
                environments: [{ name: "TestBox", available: steamReady }]
            });
            if (!request.headers().requestverificationtoken) return route.fulfill({ status: 403 });
            if (path.endsWith("/start")) {
                const body = request.postDataJSON();
                starts.push(body);
                state.sessions = Array.from({ length: body.instanceCount }, (_, index) => ({
                    ...body, index, instanceId: "player-" + index, sessionId: "viewer-" + index, groupId: "test-group",
                    projectName: "WebRTC fixture", role: index ? "client" : "host", label: index ? "Client " + index : "Host",
                    runtimeConnected: true, gameReady: true, viewerConnected: false, state: "Ready", logs: []
                }));
                state.networkLatency = {
                    groupId: "test-group", enabled: false, minRttMs: 50, maxRttMs: 100, revision: 1,
                    links: state.sessions.slice(1).map(s => ({ label: s.label, index: s.index, instanceId: s.instanceId, gameRttMs: 30 + s.index }))
                };
                // The real start endpoint returns the first player. The state
                // read that follows supplies the remaining members of its group.
                return json(state.sessions[0]);
            }
            if (path.endsWith("/viewer-grant")) {
                const { sessionId, instanceId } = state.sessions.find(s => s.sessionId === path.split("/").at(-2));
                return json({ sessionId, instanceId, token: "simulated", viewerWebSocketPath: "/api/streaming/viewer/" + sessionId });
            }
            if (path.endsWith("/latency")) {
                Object.assign(state.networkLatency, request.postDataJSON(), { revision: state.networkLatency.revision + 1 });
                const { enabled, minRttMs, maxRttMs, links } = state.networkLatency;
                for (const link of links) link.gameRttMs = 30 + link.index + (enabled ? (minRttMs + maxRttMs) / 2 : 0);
                return json({ networkLatency: state.networkLatency });
            }
            if (path.endsWith("/stop")) {
                state.sessions.forEach(s => { s.exited = true; s.state = "Stopped"; s.runtimeConnected = false; });
                state.networkLatency = null;
                return json(state);
            }
            return route.abort();
        });

        await view.addInitScript(() => {
            const senders = window.testSenders = {};
            window.testKeys = [];
            window.WebSocket = class extends EventTarget {
                static CONNECTING = 0; static OPEN = 1; static CLOSING = 2; static CLOSED = 3;
                constructor(url) {
                    super();
                    if (!new URL(url).pathname.startsWith("/api/streaming/viewer/")) throw Error("Unexpected socket");
                    this.readyState = 0;
                    this.bufferedAmount = 0;
                    this.peer = new RTCPeerConnection({ iceServers: [] });
                    this.ice = [];
                    setTimeout(() => { this.readyState = 1; this.dispatchEvent(new Event("open")); }, 0);
                }
                emit(fields) {
                    if (this.readyState !== 1) return;
                    this.dispatchEvent(new MessageEvent("message", { data: JSON.stringify({ ...this.identity, ...fields }) }));
                }
                close() {
                    this.readyState = 3;
                    clearInterval(this.timer);
                    this.track?.stop();
                    this.peer.close();
                    this.dispatchEvent(new Event("close"));
                }
                async send(raw) {
                    const packet = JSON.parse(raw);
                    const { type, sessionId, instanceId, requestId, leaseId } = packet;
                    if (type === "control.request") {
                        setTimeout(() => this.emit({ type: "control.granted", requestId, timeoutMs: 1500,
                            leaseId: "lease-" + requestId, leaseToken: "simulated" }), 10);
                    } else if (type === "control.release") {
                        setTimeout(() => this.emit({ type: "control.released", leaseId }), 10);
                    } else if (type === "signal.answer") {
                        await this.peer.setRemoteDescription({ type: "answer", sdp: packet.sdp });
                        for (const candidate of this.ice) await this.peer.addIceCandidate(candidate);
                        this.ice = [];
                    } else if (type === "signal.ice") {
                        if (this.peer.remoteDescription) await this.peer.addIceCandidate(packet);
                        else this.ice.push(packet);
                    } else if (type === "viewer.auth") {
                        this.identity = { sessionId, instanceId };
                        senders[instanceId] = this;
                        const i = Number(instanceId.at(-1)), canvas = document.createElement("canvas");
                        canvas.width = 960; canvas.height = 540;
                        const drawing = canvas.getContext("2d");
                        const paint = () => {
                            drawing.fillStyle = ["#123839", "#172a45", "#34264a", "#442d28"][i];
                            drawing.fillRect(0, 0, 960, 540);
                            drawing.fillStyle = ["#74efce", "#87b8ff", "#c9a2f6", "#ffbf9f"][i];
                            drawing.textAlign = "center";
                            drawing.font = "600 54px system-ui";
                            drawing.fillText("WebRTC test feed " + (i + 1), 480, 255);
                            drawing.font = "30px system-ui";
                            drawing.fillText("Local browser fixture", 480, 314);
                            drawing.fillRect(0, 534, Math.floor(performance.now() / 6) % 960, 6);
                        };
                        paint();
                        this.timer = setInterval(paint, 100);
                        this.track = canvas.captureStream(10).getVideoTracks()[0];
                        this.track.contentHint = "detail";
                        this.peer.addTrack(this.track);
                        this.channel = this.peer.createDataChannel("playtestops-input");
                        this.channel.onmessage = event => {
                            const packet = JSON.parse(event.data);
                            if (packet.kind === "key" && packet.down) window.testKeys.push(instanceId);
                            this.channel.send(JSON.stringify({ ...packet, type: "input.ack" }));
                        };
                        this.peer.onicecandidate = ({ candidate }) => {
                            if (candidate) this.emit({ type: "signal.ice", ...candidate.toJSON() });
                        };
                        const offer = await this.peer.createOffer();
                        await this.peer.setLocalDescription(offer);
                        this.emit({ type: "signal.offer", sdp: offer.sdp });
                    }
                }
            };
        });
        await view.setViewportSize({ width: 1440, height: 900 });
        await view.goto(origin + "/Streaming?buildId=fixture-a&players=2");
        await view.waitForFunction(() => document.getElementById("streaming-start").disabled === false);
        check(await id("instance-count").inputValue() === "2" && starts.length === 0, "demo link selects two players without auto-launching");
        await screen("setup");
        stateUnavailable = true;
        await id("refresh").click();
        await id("alert").waitFor();
        check(await id("start").isDisabled(), "a failed refresh blocks the stale launch");
        stateUnavailable = false;
        await id("refresh").click();
        await id("alert").waitFor({ state: "hidden" });
        check(await id("start").isEnabled(), "refresh recovers without a page reload");
        await id("build").selectOption("fixture-b");
        check(await id("instance-count").inputValue() === "1" && await id("instance-count").locator("option:disabled").count() === 3,
            "incompatible multiplayer options disabled");
        await id("build").selectOption("fixture-a");
        await id("profile").selectOption("arena-steam");
        check(await id("start").isDisabled() && await id("check-steam").isVisible(), "Steam advertises a local recovery control");
        await screen("steam-blocked");
        steamReady = true;
        await id("check-steam").click();
        await id("steam-sandbox-options").getByRole("checkbox").check();
        check(await id("start").isEnabled(), "rechecked sandbox available");
        await id("profile").selectOption("arena-kcp");
        await id("instance-count").selectOption("4");
        await id("capture").locator("summary").click();
        await id("width").fill("963");
        check(await id("start").isDisabled(), "odd capture dimensions blocked");
        await view.locator("[data-capture='960,540']").click();
        await screen("capture");
        await view.setViewportSize({ width: 320, height: 720 });
        await fits("320 px launch layout");
        await view.setViewportSize({ width: 390, height: 844 });
        await fits("mobile launch layout");
        await screen("mobile-setup");
        await view.setViewportSize({ width: 1440, height: 900 });
        await id("start").click();
        const waitForVideo = () => view.waitForFunction(() => document.querySelectorAll(".streaming-tile[data-ready=true][data-video=true]").length === 4, null, { timeout: 20000 });
        await waitForVideo();
        check(starts.length === 1 && starts[0].instanceCount === 4 && starts[0].width === 960 && starts[0].launchProfile === "arena-kcp", "single launch with selected settings");
        await fits("four-player grid");
        await screen("grid");
        const tiles = view.locator(".streaming-tile");
        const active = instance => view.waitForFunction(expected => window.playtestopsStreaming.controlledInstanceId === expected, instance);
        check(await view.locator(".streaming-game-rtt:visible").count() === 3, "game RTT appears once per client, separate from input RTT");
        await tiles.nth(2).locator("video").focus();
        await view.keyboard.press("Enter");
        await active("player-2");
        await view.locator("#open-jump").click();
        await active(null);
        await view.locator("#jump-dialog").waitFor();
        check(await view.evaluate(() => !window.playtestopsStreaming.controlledInstanceId), "shared page search releases keyboard-acquired control");
        await view.keyboard.press("Escape");
        await view.locator("#jump-dialog").waitFor({ state: "hidden" });
        for (let i = 0; i < 4; i++) {
            await tiles.nth(i).locator("video").click();
            await active("player-" + i);
            await view.keyboard.press("w");
        }
        await view.waitForFunction(() => window.testKeys.length >= 4);
        check((await view.evaluate(() => window.testKeys)).join(",") === "player-0,player-1,player-2,player-3", "exactly one key per intended peer");
        await view.keyboard.press("Escape");
        await active(null);
        await id("focus").click();
        await id("theater").click();
        await tiles.first().locator("video").click();
        await active("player-0");
        const sizes = await tiles.evaluateAll(nodes => nodes.map(node => node.getBoundingClientRect().width));
        check(sizes[0] > 2 * sizes[1] && sizes[1] > 0, "focus enlarges the controlled player and preserves live neighbors");
        await screen("focus");
        await view.keyboard.press("Escape");
        await active(null);
        check(await id("theater").getAttribute("aria-pressed") === "true", "Escape prioritizes player release");
        await view.waitForFunction(() => !window.playtestopsStreaming.switchingControl);
        await view.keyboard.press("Escape");
        check(await id("theater").getAttribute("aria-pressed") === "false", "second Escape exits theater");
        await id("focus").click();
        await id("metrics").click();
        await id("latency").locator("summary").click();
        await view.locator("[data-delay='80,120']").click();
        check(!state.networkLatency.enabled && (await id("latency-status").textContent()).includes("Draft only"), "delay preset leaves live relay untouched");
        await id("latency-apply").click();
        await view.waitForFunction(() => document.getElementById("streaming-latency-applied").textContent.includes("80–120"));
        await view.waitForFunction(() => [...document.querySelectorAll(".streaming-tile")].every(tile =>
            tile.querySelector("[data-metric=fps]").textContent.includes("fps")));
        check(await tiles.evaluateAll(nodes => nodes.every(node => {
            const video = node.querySelector("video");
            return node.querySelector("[data-metric=resolution]").textContent === video.videoWidth + " × " + video.videoHeight;
        })), "metrics show the received video size on every player");
        await fits("latency editor preserves video area");
        await screen("metrics");
        await id("latency-reset").click();
        await view.waitForFunction(() => document.getElementById("streaming-latency-applied").textContent.includes("Off"));
        await id("latency").locator("summary").click();
        await id("metrics").click();
        await view.evaluate(() => window.testSenders["player-1"].channel.close());
        await id("connect").click();
        await waitForVideo();
        check(await view.evaluate(() => window.playtestopsStreaming.controlledInstanceId === null), "failed input channels reconnect without taking control");
        for (const width of [320, 390, 768, 960, 1280, 1920]) {
            await view.setViewportSize({ width, height: width === 1280 ? 720 : 900 });
            await fits(width + " px grid");
            if (width === 390) await screen("mobile-grid");
            if (width === 1280) {
                await view.evaluate(() => document.documentElement.dataset.theme = "light");
                await screen("light-grid");
                await view.evaluate(() => document.documentElement.dataset.theme = "dark");
            }
        }
        await id("stop").click();
        await id("setup").waitFor();
        check(await id("ended").isVisible() && await id("start").isEnabled() && await id("session").isHidden(), "stopped tiles replaced by launch settings");
        check(await id("instance-count").inputValue() === "4" && await id("width").inputValue() === "960", "launch settings preserved");
        state.sessions = [{ sessionId: "worker", instanceId: "worker", launchProfile: "arena-load-v1", groupId: "load-check", state: "Ready" }];
        await id("refresh").click();
        await id("unattended").waitFor();
        check(await id("start").isDisabled() && await id("stop").isHidden() && await id("unattended").getAttribute("href") === "/Loads?id=load-check",
            "unattended players link to the owning run without exposing session controls");
        state.sessions = [];
        state.builds = [];
        await id("refresh").click();
        await id("demo").waitFor();
        check(/Start-PlaytestOps\.ps1 -Demo -Port 528[78] -OpenBrowser/.test(await id("demo-command").textContent()) && await id("start").isDisabled(),
            "no builds offers a guided demo path");
        check(!errors.length, "no uncaught browser errors " + errors.join(", "));
        return { checks, proof: "Browser WebRTC loopback with simulated backend and canvas players. No Unity game or Steam launch." };
    } finally { await view.close(); }
}
