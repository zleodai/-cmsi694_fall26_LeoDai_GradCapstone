(function () {
    "use strict";
    const list = document.getElementById("test-list");
    let state = "all";
    let mode = "";
    let search = "";
    let expanded = new Set();

    function prepare() {
        const controls = list.querySelector(".catalog-controls");
        if (!controls) return;
        const input = controls.querySelector("#test-search");
        const select = controls.querySelector("#test-mode");
        const matches = list.querySelector("#test-match-count");
        const none = list.querySelector("#no-test-matches");
        const table = list.querySelector(".test-table-wrap");
        const buttons = [...controls.querySelectorAll("[data-status]")];
        const rows = [...table.querySelectorAll("[data-test-id]")].map(element => {
            const content = [element.querySelector(".test-name")?.textContent, element.dataset.assembly,
                element.querySelector(".test-description > p")?.textContent].join(" ").toLowerCase();
            return { element, content };
        });
        function filter() {
            search = input.value;
            mode = select.value;
            const query = search.trim().toLowerCase();
            const counts = { all: 0, active: 0, failed: 0, passed: 0, "not-started": 0 };
            let visible = 0;
            for (const { element, content } of rows) {
                const isMatch = (!mode || element.dataset.mode === mode) && content.includes(query);
                if (isMatch) {
                    counts.all++;
                    counts[element.dataset.state]++;
                }
                element.hidden = !isMatch || (state !== "all" && element.dataset.state !== state);
                if (!element.hidden) visible++;
            }
            buttons.forEach(button => {
                button.setAttribute("aria-pressed", String(button.dataset.status === state));
                button.querySelector("span").textContent = counts[button.dataset.status];
            });
            none.hidden = visible > 0;
            table.hidden = !none.hidden;
            matches.textContent = visible + " of " + rows.length + " tests";
            matches.hidden = visible === rows.length || visible === 0;
        }

        input.value = search;
        select.value = mode;
        input.addEventListener("input", filter);
        select.addEventListener("change", filter);
        buttons.forEach(button => button.addEventListener("click", () => {
            state = button.dataset.status;
            filter();
        }));
        none.querySelector("button").addEventListener("click", () => {
            state = "all";
            select.value = input.value = "";
            filter();
            input.focus();
        });
        table.querySelectorAll("details[data-attempt]").forEach(attempt => {
            attempt.open = expanded.has(attempt.dataset.attempt);
        });
        controls.hidden = false;
        filter();
    }

    // A queue refresh replaces the list every three seconds. Keep filters and
    // currently inspected attempts without applying expansion to a new run.
    document.addEventListener("htmx:beforeSwap", event => {
        if (event.detail.target !== list) return;
        expanded = new Set([...list.querySelectorAll("details[data-attempt][open]")].map(node => node.dataset.attempt));
    });
    document.addEventListener("htmx:afterSwap", event => {
        if (event.detail.target === list) prepare();
    });
    prepare();
})();
