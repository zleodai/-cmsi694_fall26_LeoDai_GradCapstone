// Run with Playwright CLI run-code on a disposable local dashboard. Requests for branch
// rules are intercepted before navigation. Nothing is persisted or sent to a UVCS runner.
async (page) => {
    const { origin, hostname } = new URL(page.url());
    if (!["localhost", "127.0.0.1", "[::1]"].includes(hostname)) throw new Error("Use a local dashboard.");
    const view = await page.context().newPage();
    const checks = [], errors = [], writes = [];
    const check = (ok, label) => {
        if (!ok) throw new Error(label + " · " + errors.join(", "));
        checks.push(label);
    };
    const id = key => view.locator("#automation-" + key);
    const steps = id("editor-steps").locator("li.automation-editor-step");
    const kinds = steps.locator("[data-kind]");
    const save = () => id("save").click();
    const screen = name => view.screenshot({ path: "output/playwright/automations-" + name + ".png", animations: "disabled" });
    const load = { name: "Match night", seed: 58, graphicsEnabled: false, players: [4, 8, 16, 32, 64],
        load: { holdSeconds: 90, settleSeconds: 12, joinBatchSize: 4, joinIntervalSeconds: 2,
            thresholds: { minimumInputsPerSecond: 19, minimumServerTickRate: 51, clientP95RttMs: 120 } } };
    const soak = { name: "Stability check", seed: 44, graphicsEnabled: true, players: [3],
        soak: { durationMinutes: 15, thresholds: { minimumInputsPerSecond: 12, memoryGrowthMiB: 35 } } };
    const data = { bindings: [{ id: "arena", repository: "Game@fixture", branches: ["/main", "/main/staging", "/main/prod"] }],
        rules: [], runs: [], profiles: [{ id: "load", kind: "Load", profile: load }, { id: "soak", kind: "Soak", profile: soak }] };
    const old = { id: "a".repeat(32), ruleName: "Staging checks", status: "Failed", revision: 11,
        branch: "/main/staging", createdUtc: "2026-10-01T13:45:00Z",
        steps: [{ kind: "Load", status: "Failed", profile: load, reportUrl: "/Loads?id=fixture",
            message: "Client p95 RTT exceeded 120 ms." }] };
    let rejectSave = false;
    view.on("pageerror", error => errors.push(error.message));
    view.on("console", message => { if (message.type() === "error" && message.text().includes("pattern")) errors.push(message.text()); });
    await view.route("**/*", async route => {
        const request = route.request(), url = new URL(request.url());
        if (url.origin !== origin) return route.abort();
        if (url.pathname === "/api/pipelines" && request.method() === "GET") return route.fulfill({ json: data });
        if (url.pathname === "/api/pipelines/runs/" + old.id) return route.fulfill({ json: old });
        if (/^\/api\/pipelines\/rules(\/saved)?$/.test(url.pathname) && ["POST", "PUT"].includes(request.method())) {
            const body = request.postDataJSON();
            writes.push({ body, method: request.method(), headers: request.headers() });
            if (rejectSave) return route.fulfill({ status: 409, json: { error: "Runner changed. Refresh and retry." } });
            data.rules = [{ ...body, id: "saved" }];
            return route.fulfill({ json: { id: "saved" } });
        }
        if (request.method() !== "GET" || url.pathname.startsWith("/api/pipelines")) return route.abort();
        return route.continue();
    });
    try {
        await view.setViewportSize({ width: 1490, height: 990 });
        await view.goto(origin + "/Automations");
        await id("new").click();
        check(!(await id("enabled").isChecked()) && !(await id("branch").inputValue()), "Watching and branch selection are opt-in");
        await id("name").fill("Staging checks");
        await id("branch").selectOption("/main/staging");
        await view.getByRole("button", { name: "Unity tests", exact: true }).click();
        check(await kinds.count() === 2, "Unity starter includes Edit Mode and Play Mode");
        await steps.first().locator("[name=filter]").fill("-invalid");
        await save();
        check(writes.length === 0 && await steps.first().locator("[name=filter]:invalid").count(), "Invalid Unity filter cannot save");
        view.once("dialog", dialog => dialog.accept());
        await view.getByRole("button", { name: "Build + performance" }).click();
        const targets = steps.locator("[name=players]").first();
        const profiles = steps.locator("[name=workload]");
        check(await kinds.count() === 3 && await targets.inputValue() === "4, 8" &&
            await steps.locator("[name=minutes]").inputValue() === "10", "Quick settings match the server");
        await targets.fill("8, 4");
        await save();
        check(!writes.length && (await id("save-error").innerText()).includes("increasing"), "Descending targets report the offending step");
        await targets.fill("4,8,16,32,64");
        await profiles.first().selectOption("load");
        check(await targets.getAttribute("readonly") !== null && (await steps.nth(1).innerText()).includes("90 s hold"),
            "Saved load settings lock counts and display timing");
        await profiles.first().selectOption("");
        check(await targets.inputValue() === "4,8,16,32,64", "Returning to quick setup restores the manual draft");
        await profiles.first().selectOption("load");
        await profiles.last().selectOption("soak");
        check(await steps.locator("[name=minutes]").inputValue() === "15" && (await id("preview").innerText()).includes("3 players"),
            "Soak timing and roster follow the selected profile");
        await id("preview").getByRole("button", { name: "Soak test" }).focus();
        await view.keyboard.press("Enter");
        check(await kinds.nth(2).evaluate(el => document.activeElement === el), "Keyboard review links focus the matching step");
        data.profiles.push({ id: "new-profile", kind: "Load", profile: { ...load, name: "New settings" } });
        await profiles.first().locator('option[value="new-profile"]').waitFor({ state: "attached", timeout: 9000 });
        check(await profiles.first().inputValue() === "load", "New profiles appear without losing the selected profile");
        await steps.first().locator("[data-action=down]").click();
        await save();
        check(!writes.length && (await id("dependency").innerText()).includes("build"), "Reordered load cannot precede its build");
        await steps.nth(1).locator("[data-action=up]").click();
        await id("name").focus();
        await view.evaluate(() => window.scrollTo(0, 0));
        await screen("profiles");
        for (const width of [320, 390, 768, 960, 1080, 1440]) {
            await view.setViewportSize({ width, height: 960 });
            check(await view.evaluate(() => document.documentElement.scrollWidth <= innerWidth), "No overflow at " + width);
            if (width === 390) await screen("mobile");
        }
        await save();
        await id("editor").waitFor({ state: "hidden" });
        check(writes[0].method === "POST" && !!writes[0].headers.requestverificationtoken && !writes[0].body.enabled &&
            writes[0].body.steps[1].profile.load.thresholds.minimumServerTickRate === 51 &&
            writes[0].body.steps[2].profile.graphicsEnabled, "Disabled rule carries both profile snapshots and antiforgery token");
        data.profiles[0] = { id: "other", kind: "Load", profile: { ...load, seed: 99, players: [2, 4] } };
        await view.reload();
        await view.getByRole("button", { name: "Edit rule Staging checks" }).click();
        check(await profiles.first().inputValue() === "snapshot" && (await targets.inputValue()).endsWith("64"),
            "An identically named replacement cannot overwrite an existing rule");
        await id("add-step").click();
        await kinds.last().selectOption("Promote");
        const target = steps.locator("[name=target]");
        check(await target.locator("option").count() === 2 && !await target.inputValue(), "Only later destinations are offered without an implicit target");
        await target.selectOption("/main/prod");
        await steps.last().locator("[data-action=up]").click();
        await save();
        check(writes.length === 1 && (await id("dependency").innerText()).includes("last"),
            "A promotion cannot run before a later gate");
        await steps.nth(2).locator("[data-action=down]").click();
        await id("enabled").check();
        await save();
        check(writes.length === 1 && await id("promote-warning").isVisible(), "Enabled promotion needs explicit confirmation");
        await id("confirm").check();
        await id("branch").selectOption("/main");
        check(!(await id("confirm").isChecked()) && !await target.inputValue(), "Changing branch revokes confirmation and clears the target");
        await id("branch").selectOption("/main/staging");
        await target.selectOption("/main/prod");
        await id("confirm").scrollIntoViewIfNeeded();
        await screen("approval");
        await id("confirm").check();
        rejectSave = true;
        await save();
        await id("save-error").filter({ hasText: "Runner changed." }).waitFor();
        check(await id("editor").isVisible() && await kinds.count() === 4, "Failed save leaves the draft intact");
        rejectSave = false;
        await save();
        await id("editor").waitFor({ state: "hidden" });
        check(writes[2].method === "PUT" && writes[2].body.steps[1].profile.seed === 58 &&
            writes[2].body.steps.at(-1).target === "/main/prod", "Explicitly confirmed mock update keeps the original snapshot");
        await view.goto(origin + "/Automations?run=" + old.id);
        await id("runs").locator("details[open] .automation-result-steps summary").first().click();
        check(await id("runs").getByRole("link", { name: "View report" }).getAttribute("href") === origin + "/Loads?id=fixture" &&
            (await id("runs").innerText()).includes(load.name), "Archived history link opens the requested profile and report");
        await screen("history");
        data.rules = [{ ...data.rules[0], enabled: false, cursor: 11, steps: [{ kind: "Build" }] }];
        await view.goto(origin + "/Automations");
        await view.getByRole("button", { name: "Edit rule Staging checks" }).click();
        await id("enabled").check();
        await save();
        check(writes.length === 3 && (await id("confirm-label").innerText()).includes("queued runs"),
            "Resuming a paused cursor explicitly warns about immutable queued plans");
        await id("cancel").click();
        check(await view.getByRole("button", { name: "Edit rule Staging checks" }).evaluate(el => document.activeElement === el),
            "Cancel returns keyboard focus to the invoking button");
        check(!errors.length, "No script or pattern errors");
        return { checks, proof: "Playwright with mocked pipelines. No real branches, tests or promotions were run." };
    } finally { await view.close(); }
}
