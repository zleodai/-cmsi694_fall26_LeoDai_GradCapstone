// playwright-cli run-code --filename=Tools/UiVerification/dashboard-workspace.js
// Start on an isolated, disconnected dashboard. No seeds, posts or launches.
// Use a fresh browser context so operator preferences and sessions are untouched.
async page => {
    const origin = await page.evaluate(() => location.origin);
    if (!/^http:\/\/(?:127\.0\.0\.1|localhost|\[::1\]):\d+$/.test(origin))
        throw new Error("Open a disposable loopback dashboard first.");

    const browser = page.context().browser();
    const context = await browser.newContext({ viewport: {width: 1440, height: 900} });
    const errors = [];
    let count = 0;
    function check(condition, description) {
        if (!condition) throw new Error(description);
        count++;
    }

    try {
        const tab = await context.newPage();
        tab.on("pageerror", error => errors.push(error.message));
        const main = tab.locator("main");
        const nav = tab.locator("#dashboard-navigation");
        const menu = tab.getByRole("button", { name: "Menu", exact: true });
        const go = path => tab.goto(origin + path);

        await go("/");
        check(await main.getByText("No Unity Editor connected.", { exact: true }).isVisible(),
            "Expected a disconnected dashboard");
        check(await main.getByRole("link", {name: "Connect a Unity Editor"}).isVisible(),
            "Missing local setup action");
        await tab.keyboard.press("Tab");
        check(await tab.locator(".dashboard-skip").evaluate(link => link === document.activeElement),
            "The first tab stop should skip the navigation");
        await tab.keyboard.press("Enter");
        check(await main.evaluate(element => element === document.activeElement),
            "Skip link did not focus the workspace");

        await tab.locator("#collapse-sidebar").click();
        await tab.reload();
        check((await nav.boundingBox()).width < 80, "Compact navigation preference did not persist");
        await tab.locator("#collapse-sidebar").click();
        await tab.keyboard.press("Control+k");
        const filter = tab.locator("#jump-filter");
        await filter.fill("no-such-page");
        check(await tab.locator("#jump-empty").isVisible(), "Missing no-results feedback");
        await filter.fill("editor");
        await tab.keyboard.press("Enter");
        await tab.waitForURL(origin + "/Editors");
        check(await main.getByRole("button", { name: "Generate pairing code" }).isVisible(),
            "Editor pairing action is unavailable");
        const theme = tab.locator("html");
        const previous = await theme.getAttribute("data-theme");
        await tab.locator("#theme-toggle").click();
        await tab.reload();
        check(await theme.getAttribute("data-theme") !== previous, "Theme did not persist");

        const links = await nav.locator("a").evaluateAll(items => items.map(link => link.getAttribute("href")));
        check(links.every(path => path && /^\/(?!\/)/.test(path)) && new Set(links).size === links.length,
            "Navigation contains invalid or duplicate destinations");
        for (const width of [320, 390, 768, 959, 960, 1180, 1440]) {
            await tab.setViewportSize({width, height: 860});
            await go("/");
            if (width < 960) {
                check(!await nav.isVisible(), "Mobile navigation should initially be closed");
                await menu.click();
                check(await nav.isVisible(), "Menu did not open");
                await tab.keyboard.press("Escape");
                check(!await nav.isVisible() && await menu.evaluate(button => button === document.activeElement),
                    "Escape did not restore menu focus");
            }
            for (const path of [...links, "/Runs/invalid-id"]) {
                const response = await go(path);
                check(path.endsWith("/invalid-id") ? response.status() === 404 : response.ok(),
                    "Unexpected HTTP response at " + path);
                const valid = await tab.evaluate(() => document.documentElement.scrollWidth <= innerWidth
                    && document.querySelectorAll("main h1").length === 1
                    && document.querySelectorAll('#dashboard-navigation a[aria-current="page"]').length === 1);
                check(valid, path + " has overflow, incorrect page headings or navigation at " + width + "px");
            }
        }
        check(!errors.length, "Page errors: " + errors.join(", "));
    } finally {
        await context.close();
    }

    const noScript = await browser.newContext({ javaScriptEnabled: false, viewport: { width: 390, height: 844 } });
    try {
        const tab = await noScript.newPage();
        await tab.goto(origin + "/Editors");
        check(await tab.locator("#dashboard-navigation").isVisible(), "Navigation unavailable without JavaScript");
        check(await tab.getByRole("button", {name: "Generate pairing code"}).isVisible(),
            "Manual pairing unavailable without JavaScript");
    } finally {
        await noScript.close();
    }
    return { passed: count };
}
