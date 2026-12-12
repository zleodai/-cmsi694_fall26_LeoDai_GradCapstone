(() => {
    "use strict";

    const root = document.getElementById("automations");
    if (!root || root.dataset.local !== "true") return;

    const element = (name) => document.getElementById(`automation-${name}`);
    const kinds = {
        Style: "Code style",
        EditMode: "Unity Edit Mode tests",
        PlayMode: "Unity Play Mode tests",
        Build: "Build",
        Load: "Load test",
        Soak: "Soak test",
        Promote: "Promote"
    };
    const { formatUtc } = window.PlaytestOpsTime;
    const editor = element("editor");
    const runRows = new Map();
    const ruleRows = new Map();
    let bindings = [];
    let editingId = null;
    let editorTrigger = null;
    let nextStepId = 0;
    let saving = false;
    let refreshing = false;

    function node(tag, text, className) {
        const result = document.createElement(tag);
        if (text != null) result.textContent = text;
        if (className) result.className = className;
        return result;
    }

    function button(text, onClick) {
        const result = node("button", text, "btn btn-outline-secondary btn-sm");
        result.type = "button";
        result.addEventListener("click", onClick);
        return result;
    }

    async function request(path = "", options) {
        const response = await fetch(`/api/pipelines${path}`, {
            cache: "no-store",
            signal: AbortSignal.timeout(10000),
            ...options
        });
        if (!response.ok) {
            const problem = await response.json().catch(() => null);
            const errors = Object.values(problem?.errors ?? {}).flat().join(" ");
            throw new Error(errors || problem?.detail || problem?.message || problem?.error ||
                problem?.title || `Request failed (HTTP ${response.status}).`);
        }
        return response.json();
    }

    function setOptions(select, options, selected) {
        select.replaceChildren(...options.map(([value, label]) => new Option(label, value)));
        if (options.some(([value]) => value === selected)) select.value = selected;
    }

    function bindingBranches() {
        return bindings.find(({ id }) => id === element("binding").value)?.branches ?? [];
    }

    function updateTargets() {
        for (const target of editor.querySelectorAll("[data-target]")) {
            setTargetOptions(target, target.value);
        }
    }

    function setTargetOptions(select, selected) {
        const branches = bindingBranches();
        const laterBranches = branches.slice(branches.indexOf(element("branch").value) + 1);
        setOptions(select, [["", "Select a target branch"], ...laterBranches.map((branch) => [branch, branch])], selected);
    }

    function updateBranches(selected) {
        setOptions(element("branch"), bindingBranches().map((branch) => [branch, branch]), selected);
        updateTargets();
    }

    function field(labelText, input, id) {
        input.id = id;
        const label = node("label", labelText, "form-label");
        label.htmlFor = input.id;
        const wrapper = node("div");
        wrapper.append(label, input);
        return wrapper;
    }

    function addStep(step = { kind: "EditMode" }) {
        const id = `automation-step-${++nextStepId}`;
        const row = node("li", null, "automation-editor-step");
        const kind = node("select", null, "form-select");
        const parameters = node("div");
        const actions = node("div", null, "automation-buttons");
        setOptions(kind, Object.entries(kinds), step.kind);

        function renderParameters(values = {}) {
            parameters.replaceChildren();
            if (kind.value === "EditMode" || kind.value === "PlayMode") {
                const filter = node("input", null, "form-control");
                filter.value = values.filter ?? "";
                filter.maxLength = 1024;
                filter.name = "filter";
                filter.required = true;
                filter.pattern = '\\s*[^\\s"\\x00-\\x1F\\x7F-\\x9F\\-][^"\\x00-\\x1F\\x7F-\\x9F]*';
                filter.title = "Enter a Unity Test Framework filter without quotation marks or a leading hyphen.";
                parameters.append(field("Unity test filter (required)", filter, `${id}-filter`));
            }
            if (kind.value === "Load" || kind.value === "Soak") {
                const load = kind.value === "Load";
                const players = node("input", null, "form-control");
                players.name = "players";
                players.required = true;
                players.value = (values.players ?? (load ? [4, 8] : [2])).join(", ");
                if (load) {
                    players.pattern = "\\s*(4(\\s*,\\s*8)?|8(\\s*,\\s*4)?)\\s*";
                    players.title = "Choose 4, 8, or both as comma-separated player targets.";
                } else {
                    players.type = "number";
                    players.min = "2";
                    players.max = "4";
                }
                parameters.append(field(load ? "Player targets (comma separated)" : "Players", players, `${id}-players`));
            }
            if (kind.value === "Soak") {
                const minutes = node("input", null, "form-control");
                minutes.name = "minutes";
                minutes.type = "number";
                minutes.min = "5";
                minutes.max = "120";
                minutes.required = true;
                minutes.value = values.minutes ?? 10;
                parameters.append(field("Duration (minutes)", minutes, `${id}-minutes`));
            }
            if (kind.value === "Promote") {
                const target = node("select", null, "form-select");
                target.name = "target";
                target.dataset.target = "";
                target.required = true;
                setTargetOptions(target, values.target);
                parameters.append(field("Target branch", target, `${id}-target`));
            }
        }

        kind.addEventListener("change", () => {
            renderParameters();
            labelSteps();
        });

        function move(direction, trigger) {
            const neighbor = direction < 0 ? row.previousElementSibling : row.nextElementSibling;
            if (!neighbor) return;
            if (direction < 0) neighbor.before(row);
            else row.before(neighbor);
            labelSteps();
            (trigger.disabled ? (direction < 0 ? down : up) : trigger).focus();
        }
        const up = button("Move up", () => move(-1, up));
        const down = button("Move down", () => move(1, down));
        const remove = button("Remove", () => {
            const neighbor = row.nextElementSibling ?? row.previousElementSibling;
            row.remove();
            labelSteps();
            (neighbor?.querySelector("[data-kind]") ?? element("add-step")).focus();
        });
        up.dataset.action = "up";
        down.dataset.action = "down";
        remove.dataset.action = "remove";
        kind.dataset.kind = "";
        actions.append(up, down, remove);
        row.append(field("Step type", kind, id), parameters, actions);
        element("editor-steps").append(row);
        renderParameters(step);
        labelSteps();
        return kind;
    }

    function labelSteps() {
        const rows = [...element("editor-steps").children];
        element("add-step").disabled = rows.length >= 100;
        rows.forEach((row, index) => {
            const label = `Step ${index + 1}`;
            row.querySelector("label").textContent = `${label} type`;
            const kind = row.querySelector("[data-kind]").value;
            const up = row.querySelector('[data-action="up"]');
            const down = row.querySelector('[data-action="down"]');
            const remove = row.querySelector('[data-action="remove"]');
            up.disabled = index === 0;
            down.disabled = index === rows.length - 1;
            up.setAttribute("aria-label", `Move step ${index + 1} (${kinds[kind]}) up`);
            down.setAttribute("aria-label", `Move step ${index + 1} (${kinds[kind]}) down`);
            remove.setAttribute("aria-label", `Remove step ${index + 1} (${kinds[kind]})`);
        });
    }

    function editorSteps() {
        return [...element("editor-steps").children].map((row) => {
            const kind = row.querySelector("[data-kind]").value;
            const value = (name) => row.querySelector(`[name="${name}"]`)?.value.trim();
            return {
                kind,
                target: value("target") || null,
                players: value("players")?.split(",").map(Number) ?? null,
                minutes: Number(value("minutes") ?? 10),
                filter: value("filter") || null
            };
        });
    }

    function openEditor(rule, trigger) {
        if (saving) return;
        editorTrigger = trigger;
        editingId = rule?.id ?? null;
        element("editor-title").textContent = rule ? "Edit rule" : "New rule";
        element("name").value = rule?.name ?? "";
        element("enabled").checked = rule?.enabled ?? true;
        setOptions(element("binding"), bindings.map(({ id, repository }) =>
            [id, `${id} · ${repository}`]), rule?.bindingId);
        updateBranches(rule?.branch);
        element("editor-steps").replaceChildren();
        for (const step of rule?.steps ?? [{ kind: "EditMode" }]) addStep(step);
        element("save-error").textContent = "";
        element("save-status").textContent = "";
        editor.hidden = false;
        element("name").focus();
    }

    function closeEditor() {
        editor.hidden = true;
        element("save-error").textContent = "";
        (editorTrigger?.isConnected ? editorTrigger : element("new")).focus();
    }

    async function save(event) {
        event.preventDefault();
        if (saving) return;
        const steps = editorSteps();
        const error = element("save-error");
        element("save-status").textContent = "";
        error.textContent = "";
        if (!steps.length) {
            error.textContent = "Add at least one step.";
            element("add-step").focus();
            return;
        }
        const name = element("name").value.trim();
        if (!name) {
            error.textContent = "Enter a rule name.";
            element("name").focus();
            return;
        }
        const data = {
            name,
            bindingId: element("binding").value,
            branch: element("branch").value,
            enabled: element("enabled").checked,
            steps
        };
        saving = true;
        element("save-status").textContent = "Saving rule…";
        element("fields").disabled = true;
        try {
            await request(editingId ? `/rules/${encodeURIComponent(editingId)}` : "/rules", {
                method: editingId ? "PUT" : "POST",
                signal: AbortSignal.timeout(130000),
                headers: {
                    "Content-Type": "application/json",
                    RequestVerificationToken: editor.elements.__RequestVerificationToken.value
                },
                body: JSON.stringify(data)
            });
            closeEditor();
            element("save-status").textContent = `Saved ${data.name}.`;
        } catch (failure) {
            element("save-status").textContent = "";
            error.textContent = failure.message;
        } finally {
            saving = false;
            element("fields").disabled = false;
        }
        if (editor.hidden) await refresh();
    }

    function renderRules(rules) {
        reconcile(element("rules"), ruleRows, rules, (rule, row) => {
            row.rule = rule;
            if (row.name) return row;
            row.name = node("strong");
            row.state = node("span", null, "automation-status");
            const heading = node("div", null, "automation-heading");
            heading.append(row.name, row.state);
            row.meta = node("div", null, "automation-meta");
            row.steps = node("div", null, "automation-meta");
            row.error = node("p", null, "automation-message text-danger");
            if (editor) {
                row.edit = button("Edit", () => openEditor(row.rule, row.edit));
                heading.append(row.edit);
            }
            row.item.append(heading, row.meta, row.steps, row.error);
            return row;
        }, (rule, row) => {
            const binding = bindings.find(({ id }) => id === rule.bindingId);
            setText(row.name, rule.name);
            setText(row.state, rule.enabled ? "Enabled" : "Disabled");
            const cursor = rule.cursor == null ? "" : ` · Last detected changeset ${rule.cursor}`;
            setText(row.meta, `Watched branch: ${rule.branch} · Test runner: ${rule.bindingId}${cursor}`);
            setText(row.steps, rule.steps.map((step) =>
                step.target ? `${kinds[step.kind] ?? step.kind} to ${step.target}` : kinds[step.kind] ?? step.kind).join(" → "));
            setText(row.error, [
                !binding ? "Restore this test runner in the dashboard host configuration to edit the rule." : "",
                rule.scanError
            ].filter(Boolean).join(" "));
            if (row.edit) {
                row.edit.disabled = !binding;
                row.edit.setAttribute("aria-label", `Edit rule ${rule.name}`);
            }
        });
        element("no-rules").hidden = rules.length > 0;
    }

    function reconcile(list, rows, data, setup, update) {
        const present = new Set();
        let next = list.firstElementChild;
        for (const entry of data) {
            const row = setup(entry, rows.get(entry.id) ?? { item: node("li") });
            rows.set(entry.id, row);
            present.add(entry.id);
            update(entry, row);
            if (row.item !== next) list.insertBefore(row.item, next);
            next = row.item.nextElementSibling;
        }
        for (const [id, row] of rows) {
            if (present.has(id)) continue;
            row.item.remove();
            rows.delete(id);
        }
    }

    function setText(target, value) {
        if (target.textContent !== value) target.textContent = value;
    }

    function timing(result) {
        const parts = [];
        if (result.startedUtc) parts.push(`Started ${formatUtc(result.startedUtc)}`);
        if (result.finishedUtc) parts.push(`Finished ${formatUtc(result.finishedUtc)}`);
        return parts.join(" · ");
    }

    function reportLink(url, label) {
        if (!url) return null;
        try {
            const linkUrl = new URL(url, window.location.origin);
            if (linkUrl.origin !== window.location.origin || !["http:", "https:"].includes(linkUrl.protocol)) return null;
            const link = node("a", label);
            link.href = linkUrl.href;
            return link;
        } catch {
            return null;
        }
    }

    function renderRunSteps(row, run) {
        for (const [index, step] of run.steps.entries()) {
            let state = row.stepRows[index];
            if (!state) {
                const item = node("li");
                const details = node("details");
                const summary = node("summary");
                const body = node("div", null, "automation-run-body");
                details.append(summary, body);
                item.append(details);
                row.steps.append(item);
                state = { item, summary, body, content: null };
                row.stepRows.push(state);
            }
            setText(state.summary, `${kinds[step.kind] ?? step.kind} · ${step.status}`);
            const content = JSON.stringify(step);
            if (state.content === content) continue;
            state.content = content;
            const result = [];
            const times = timing(step);
            if (times) result.push(node("p", times, "automation-meta mb-1"));
            if (step.message) result.push(node("p", step.message, "automation-step-message"));
            if (step.filter) result.push(node("p", `Test filter: ${step.filter}`, "automation-meta mb-1"));
            if (step.target) result.push(node("p", `Target branch ${step.target}`, "automation-meta mb-1"));
            if (step.expectedTarget != null) {
                result.push(node("p", `Expected target changeset ${step.expectedTarget}`, "automation-meta mb-1"));
            }
            if (step.targetRevision != null) {
                result.push(node("p", `Destination changeset ${step.targetRevision}`, "automation-meta mb-1"));
            }
            const links = node("div", null, "automation-links");
            const report = reportLink(step.reportUrl, step.kind === "Build" ? "View build" : "View report");
            const build = step.buildId && reportLink(
                `/Builds/${encodeURIComponent(step.buildId)}`, "View build");
            const evidenceLinks = (step.evidence ?? []).map((file) => reportLink(file.url, file.name)).filter(Boolean);
            if (report && !evidenceLinks.some((link) => link.href === report.href)) links.append(report);
            if (build && build.href !== report?.href) links.append(build);
            links.append(...evidenceLinks);
            if (links.childElementCount) result.push(links);
            if (!result.length) result.push(node("p", "No details available yet.", "automation-message"));
            state.body.replaceChildren(...result);
        }
        while (row.stepRows.length > run.steps.length) row.stepRows.pop().item.remove();
        setText(row.outcome, [timing(run), run.message].filter(Boolean).join(" · "));
        setText(row.message, run.steps.length ? "" : "No steps recorded yet.");
    }

    async function loadRun(id, row) {
        if (row.loading || !row.details.open) return;
        row.loading = true;
        try {
            const run = await request(`/runs/${encodeURIComponent(id)}`);
            renderRunSteps(row, run);
        } catch (failure) {
            setText(row.message, `Unable to load step details. ${failure.message}`);
        } finally {
            row.loading = false;
        }
    }

    function renderRuns(runs) {
        reconcile(element("runs"), runRows, runs, (run, row) => {
            if (row.details) return row;
            row.details = node("details");
            const summary = node("summary");
            const heading = node("span", null, "automation-summary");
            row.title = node("span");
            row.status = node("span", null, "automation-status");
            heading.append(row.title, row.status);
            summary.append(heading);
            const body = node("div", null, "automation-run-body");
            row.meta = node("div", null, "automation-meta");
            row.outcome = node("p", null, "automation-step-message");
            row.message = node("p", "Loading step details…", "automation-message");
            row.message.setAttribute("role", "status");
            row.steps = node("ol", null, "automation-result-steps");
            row.stepRows = [];
            body.append(row.meta, row.outcome, row.message, row.steps);
            row.details.append(summary, body);
            row.details.addEventListener("toggle", () => void loadRun(run.id, row));
            row.item.append(row.details);
            return row;
        }, (run, row) => {
            setText(row.title, `${run.ruleName} · ${run.branch} · Changeset ${run.revision}`);
            setText(row.status, run.status);
            setText(row.meta, formatUtc(run.createdUtc));
        });
        element("no-runs").hidden = runs.length > 0;
    }

    async function refresh() {
        if (refreshing) return;
        refreshing = true;
        try {
            const dashboard = await request();
            bindings = dashboard.bindings;
            const hasRunner = bindings.some(({ branches }) => branches.length > 0);
            if (editor) {
                element("new").hidden = !hasRunner;
                element("no-bindings").hidden = hasRunner;
            }
            setText(element("no-rules"), hasRunner ? "No branch rules yet." : "No branch rules are saved.");
            element("rule-help").hidden = !editor || !hasRunner || dashboard.rules.length > 0;
            renderRules(dashboard.rules);
            const hasActiveRule = dashboard.rules.some((rule) =>
                rule.enabled && bindings.some((runner) => runner.id === rule.bindingId));
            let emptyHistory = "No runs yet. Set up a test runner to create your first rule.";
            if (hasActiveRule) {
                emptyHistory = "No runs yet. Check in a new changeset on a watched branch to start a run.";
            } else if (hasRunner) {
                emptyHistory = "No runs yet. Save an enabled branch rule to start watching for changesets.";
            }
            setText(element("no-runs"), emptyHistory);
            renderRuns(dashboard.runs);
            element("run-help").hidden = dashboard.runs.length === 0;
            setText(element("connection"), "");
            for (const [id, row] of runRows) void loadRun(id, row);
        } catch (failure) {
            setText(element("connection"), `Automations are unavailable right now. ${failure.message} Retrying…`);
        } finally {
            refreshing = false;
        }
    }

    if (editor) {
        element("new").addEventListener("click", (event) => openEditor(null, event.currentTarget));
        element("cancel").addEventListener("click", closeEditor);
        element("binding").addEventListener("change", () => updateBranches());
        element("branch").addEventListener("change", updateTargets);
        element("add-step").addEventListener("click", () => addStep().focus());
        editor.addEventListener("submit", save);
    }
    void refresh();
    window.setInterval(() => void refresh(), 3000);
})();
