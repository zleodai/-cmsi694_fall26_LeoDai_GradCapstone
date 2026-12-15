(() => {
    "use strict";

    const root = document.getElementById("automations");
    if (!root || root.dataset.local !== "true") return;

    const element = (name) => document.getElementById(`automation-${name}`);
    const kinds = {
        Style: "Whitespace and final newline",
        EditMode: "Unity Edit Mode tests",
        PlayMode: "Unity Play Mode tests",
        Build: "Build Windows player",
        Load: "Load test",
        Soak: "Soak test",
        Promote: "Promote"
    };
    const { formatUtc } = window.PlaytestOpsTime;
    const editor = element("editor");
    const runRows = new Map();
    const ruleRows = new Map();
    let bindings = [];
    let profiles = [];
    const selectedRun = new URLSearchParams(location.search).get("run");
    let openedSelection = false;
    let editingId = null;
    let originalRule = null;
    let editedSteps = false;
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
        const index = branches.indexOf(element("branch").value);
        const later = index < 0 ? [] : branches.slice(index + 1);
        setOptions(select, [["", later.length ? "Select a target branch" : "No later branch configured"],
            ...later.map((branch) => [branch, branch])], selected);
    }

    function updateBranches(selected) {
        const options = bindingBranches().map((branch) => [branch, branch]);
        if (!options.some(([branch]) => branch === selected)) options.unshift(["", "Select a branch"]);
        setOptions(element("branch"), options, selected);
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

    function workloadSummary(kind, profile) {
        const load = kind === "Load";
        const settings = profile?.load ?? profile?.soak;
        const limits = settings?.thresholds;
        const hold = settings?.holdSeconds ?? 30;
        const settle = settings?.settleSeconds ?? 15;
        const mode = profile?.graphicsEnabled ? "Rendered" : "Headless";
        const summary = load ? `${mode} · ${settle} s settling + ${hold} s hold per stage` : mode + " · Continuous play";
        const details = node("details", null, "automation-limits");
        details.append(node("summary", summary));
        const points = node("ul");
        const rate = limits?.minimumInputsPerSecond ?? (load ? 15 : 10);
        const latency = limits?.clientP95RttMs ?? (load ? 150 : 250);
        const cpu = limits?.cpuPercent ?? 90;
        points.append(node("li", `Each player needs at least ${rate} accepted inputs/s. Client p95 RTT must stay within ${latency} ms.`));
        if (load) {
            points.append(node("li", `Join in groups of ${settings?.joinBatchSize ?? 4} every ${settings?.joinIntervalSeconds ?? 2} s. Activity seed ${profile?.seed ?? 39}.`),
                node("li", `Server limits · ${cpu}% CPU, ${limits?.serverPrivateMiB ?? 2048} MiB private memory. At least ${limits?.minimumServerTickRate ?? 45} ticks/s and ${limits?.minimumAcceptancePercent ?? 95}% input acceptance.`));
        } else {
            points.append(node("li", `Activity seed ${profile?.seed ?? 38}. Allow ${limits?.warmupSeconds ?? 30} s of warmup. CPU limit ${cpu}%, memory growth limit ${limits?.memoryGrowthMiB ?? 256} MiB.`));
        }
        points.append(node("li", "Branch rules also require sufficient measurements for every player, zero game errors and successful cleanup."));
        details.append(points);
        return details;
    }

    function workloadFields(parameters, id, kind, values) {
        const load = kind === "Load";
        const list = node("select", null, "form-select");
        list.name = "workload";
        const players = node("input", null, "form-control");
        players.name = "players";
        players.required = true;
        if (load) {
            players.maxLength = 1024;
            players.addEventListener("input", () => {
                const totals = players.value.split(",").map(part => part.trim());
                const valid = totals.every((v, i) => /^[0-9]+$/.test(v) && Number(v) >= 2 &&
                    Number(v) <= 2147483647 && (i === 0 || Number(v) > Number(totals[i - 1])));
                players.setCustomValidity(valid ? "" : "Use increasing player counts starting at two or more, such as 4, 8, 16, 32.");
            });
        } else {
            players.type = "number";
            players.min = "2";
            players.max = "4";
        }
        const minutes = node("input", null, "form-control");
        const inputs = node("div", null, "automation-workload");
        inputs.append(field("Workload profile", list, id + "-workload"),
            field(load ? "Player totals, comma separated" : "Players", players, id + "-players"));
        if (!load) {
            minutes.name = "minutes";
            minutes.type = "number";
            minutes.min = "5";
            minutes.max = "120";
            minutes.required = true;
            inputs.append(field("Minutes", minutes, id + "-minutes"));
        }
        const limits = node("div");
        const help = node("p", null, "automation-message");
        const link = node("a", load ? "Manage load profiles" : "Manage soak profiles");
        link.href = load ? "/Loads" : "/Soaks";
        link.target = "_blank";
        link.rel = "noopener";
        link.title = "Opens in a new tab";
        parameters.append(inputs, limits, help);
        let quickPlayers = ((!values.profile && values.players) || (load ? [4, 8] : [2])).join(", ");
        let quickMinutes = values.profile ? 10 : (values.minutes ?? 10);
        players.addEventListener("input", () => { if (!list.snapshot) quickPlayers = players.value; });
        minutes.addEventListener("input", () => { if (!list.snapshot) quickMinutes = minutes.value; });

        // The original snapshot survives library deletion and reuse of the same display name.
        const choices = new Map();
        list.refreshChoices = (selected = list.value) => {
            choices.clear();
            if (values.profile) choices.set("snapshot", values.profile);
            for (const item of profiles) if (item.kind === kind) choices.set(item.id, item.profile);
            const missing = selected && !choices.has(selected) && list.snapshot;
            if (missing) choices.set(selected, list.snapshot);
            const options = [...choices].map(([key, profile]) => [key, profile.name +
                (key === "snapshot" ? " (saved rule)" : missing && key === selected ? " (this draft)" : "")]);
            setOptions(list, [["", "Quick setup"], ...options], selected);
        };
        function apply() {
            list.snapshot = choices.get(list.value) ?? null;
            players.readOnly = minutes.readOnly = !!list.snapshot;
            players.value = list.snapshot ? list.snapshot.players.join(", ") : quickPlayers;
            if (!load) minutes.value = list.snapshot?.soak.durationMinutes ?? quickMinutes;
            players.dispatchEvent(new Event("input"));
            limits.replaceChildren(workloadSummary(kind, list.snapshot));
            help.replaceChildren(list.snapshot ? "This rule keeps a copy of these settings. " :
                "Use a saved profile to match a manual test. ", link);
        }
        list.refreshChoices(values.profile ? "snapshot" : "");
        list.addEventListener("change", apply);
        apply();
    }

    function addStep(step = { kind: "EditMode" }) {
        const id = `automation-step-${++nextStepId}`;
        const row = node("li", null, "automation-editor-step");
        const kind = node("select", null, "form-select");
        const parameters = node("div", null, "automation-parameters");
        const heading = node("div", null, "automation-step-heading");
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
                filter.placeholder = "e.g. Game.Tests.LobbyTests";
                const hint = node("p", "Use a Unity test name or filter. At least one test must match and all must pass.", "automation-message");
                hint.id = id + "-hint";
                filter.setAttribute("aria-describedby", hint.id);
                parameters.append(field("Unity test filter (required)", filter, id + "-filter"), hint);
            }
            if (kind.value === "Style") parameters.append(node("p",
                "Checks C# files for trailing whitespace and final newlines using the game's .editorconfig. At least one rule must apply.", "automation-message"));
            if (kind.value === "Build") parameters.append(node("p",
                "Builds a Windows player from this changeset for the checks that follow.", "automation-message"));
            if (kind.value === "Load" || kind.value === "Soak") workloadFields(parameters, id, kind.value, values);
            if (kind.value === "Promote") {
                const target = node("select", null, "form-select");
                target.name = "target";
                target.dataset.target = "";
                target.required = true;
                setTargetOptions(target, values.target);
                parameters.append(field("Target branch", target, id + "-target"), node("p",
                    "Automatically merges the tested changeset after every earlier step passes. Choose a later branch in this runner's configuration.", "automation-message"));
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
        const up = button("↑", () => move(-1, up));
        const down = button("↓", () => move(1, down));
        const remove = button("Remove", () => {
            const neighbor = row.nextElementSibling ?? row.previousElementSibling;
            row.remove();
            labelSteps();
            (neighbor?.querySelector("[data-kind]") ?? element("add-step")).focus();
        });
        up.dataset.action = "up";
        down.dataset.action = "down";
        remove.dataset.action = "remove";
        up.title = "Move up";
        down.title = "Move down";
        kind.dataset.kind = "";
        actions.append(up, down, remove);
        heading.append(field("Step type", kind, id), actions);
        row.append(heading, parameters, node("p", null, "automation-problem"));
        element("editor-steps").append(row);
        renderParameters(step);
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
        editedSteps = true;
        review();
    }

    function review() {
        const branch = element("branch").value;
        const enabled = element("enabled").checked;
        const preview = element("preview");
        const rows = [...element("editor-steps").children];
        const steps = editorSteps();
        const confirm = element("confirm");
        confirm.checked = false;
        element("save-error").textContent = "";
        element("trigger").textContent = branch ? "On check-in to " + branch : "Choose a watched branch.";
        let built = false;
        let firstProblem = "";
        preview.replaceChildren();
        steps.forEach((step, index) => {
            const row = rows[index];
            const kind = row.querySelector("[data-kind]");
            const link = button(kinds[step.kind], () => kind.focus());
            link.className = "automation-jump";
            const item = node("li");
            item.append(link);
            let reason = "";
            let detail = step.filter || step.target;
            if (step.kind === "Build") built = true;
            if (step.kind === "Load" || step.kind === "Soak") {
                if (!built) reason = "Add a build before this test or move the build above it.";
                if (row.querySelector("[name=players]").validity.valid && !row.querySelector("[name=minutes]:invalid")) {
                    const workload = step.kind === "Load" ? step.players.join(" → ") + " players"
                        : `${step.players[0]} players · ${step.minutes} min`;
                    detail = [step.profile?.name, workload].filter(Boolean).join(" · ");
                } else detail = "Check the player counts and timing.";
            }
            if (step.kind === "Promote") {
                if (!index || index !== steps.length - 1) reason = "Put promotion last, after at least one check.";
                else if (branch && row.querySelector("[data-target]").options.length === 1)
                    reason = "This branch has no later target. Choose another source or remove promotion.";
            }
            kind.setCustomValidity(reason);
            setText(row.querySelector(".automation-problem"), reason);
            if (reason && !firstProblem) firstProblem = `Step ${index + 1} · ${reason}`;
            if (detail) item.append(node("span", detail, "automation-meta"));
            preview.append(item);
        });
        setText(element("dependency"), steps.length ? firstProblem : "Add at least one step.");
        const sameSource = originalRule && originalRule.bindingId === element("binding").value &&
            originalRule.branch === branch && originalRule.cursor != null;
        const approval = [];
        const target = steps.find(step => step.kind === "Promote")?.target;
        if (enabled && target && !firstProblem)
            approval.push(`Allow automatic merges from ${branch} into ${target} after all checks pass.`);
        if (enabled && sameSource && !originalRule.enabled)
            approval.push("Resume any queued runs with their original steps, including any automatic merges.");
        confirm.required = approval.length > 0;
        element("promote-warning").hidden = !confirm.required;
        setText(element("confirm-label"), approval.join(" "));
        setText(element("enabled-hint"), enabled
            ? (sameSource ? "Watching continues from the last detected changeset. Queued runs keep their original steps."
                : "Watching starts at the current branch head. The next check-in starts a run.")
            : (originalRule?.enabled ? "Stops watching and pauses queued runs. Running steps and any later promotions in those runs can still finish."
                : "Leave this off to save the rule without watching for changesets."));
        setText(element("save"), enabled ? "Save enabled rule" : "Save disabled rule");
    }

    function useSequence(kindsToAdd) {
        if (editedSteps && element("editor-steps").childElementCount &&
            !window.confirm("Replace this draft's steps with the selected sequence?")) return;
        element("editor-steps").replaceChildren();
        for (const kind of kindsToAdd) addStep({ kind });
        labelSteps();
        editedSteps = false;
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
                filter: value("filter") || null,
                profile: row.querySelector('[name="workload"]')?.snapshot ?? null
            };
        });
    }

    function openEditor(rule, trigger) {
        if (saving) return;
        originalRule = rule;
        editorTrigger = trigger;
        editingId = rule?.id ?? null;
        element("editor-title").textContent = rule ? "Edit rule" : "New rule";
        element("name").value = rule?.name ?? "";
        element("enabled").checked = rule?.enabled ?? false;
        element("starters").hidden = !!rule;
        setOptions(element("binding"), bindings.map(({ id, repository }) =>
            [id, `${id} · ${repository}`]), rule?.bindingId);
        updateBranches(rule?.branch);
        element("editor-steps").replaceChildren();
        for (const step of rule?.steps ?? [{ kind: "EditMode" }]) addStep(step);
        labelSteps();
        editedSteps = false;
        element("save-error").textContent = "";
        element("save-status").textContent = "";
        element("overview").hidden = true;
        editor.hidden = false;
        element("name").focus();
        editor.scrollIntoView({ block: "start" });
    }

    function closeEditor() {
        editor.hidden = true;
        element("overview").hidden = false;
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
        if (!bindings.some(b => b.id === data.bindingId && b.branches.includes(data.branch))) {
            error.textContent = "This runner or branch is no longer configured. Reopen the rule to review the available runners.";
            return;
        }
        saving = true;
        element("save-status").textContent = "Saving rule…";
        const label = element("save").textContent;
        element("save").textContent = "Saving…";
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
            element("save-status").textContent = `Saved ${data.name}. ${data.enabled ? "Watching " + data.branch + "." : "Watching is disabled."}`;
        } catch (failure) {
            element("save-status").textContent = "";
            error.textContent = failure.message;
        } finally {
            saving = false;
            element("fields").disabled = false;
            element("save").textContent = label;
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
            row.state.dataset.status = rule.enabled ? "Enabled" : "Disabled";
            const cursor = rule.cursor == null ? "" : ` · Last detected changeset ${rule.cursor}`;
            setText(row.meta, `Watched branch: ${rule.branch} · Test runner: ${rule.bindingId}${cursor}`);
            setText(row.steps, rule.steps.map((step) =>
                step.profile ? kinds[step.kind] + " (" + step.profile.name + ")" :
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
            if (step.profile) {
                result.push(node("p", "Workload profile · " + step.profile.name, "automation-meta mb-1"),
                    workloadSummary(step.kind, step.profile));
            }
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
            row.status.dataset.status = run.status;
            setText(row.meta, formatUtc(run.createdUtc));
        });
        element("no-runs").hidden = runs.length > 0;
    }

    async function refresh() {
        if (refreshing) return;
        refreshing = true;
        try {
            const dashboard = await request();
            const incoming = dashboard.profiles ?? [];
            const profilesChanged = !editor.hidden && JSON.stringify(profiles) !== JSON.stringify(incoming);
            profiles = incoming;
            if (profilesChanged) {
                for (const list of editor.querySelectorAll("[name=workload]")) list.refreshChoices();
            }
            const requested = selectedRun && /^[a-f0-9]{32}$/i.test(selectedRun);
            if (requested && !dashboard.runs.some(r => r.id === selectedRun)) {
                try {
                    dashboard.runs.unshift(await request("/runs/" + selectedRun));
                } catch {
                    setText(element("history-error"), "That saved run could not be opened. Showing recent runs.");
                }
            }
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
            if (editor.hidden && !openedSelection && requested && runRows.has(selectedRun)) {
                openedSelection = true;
                const detail = runRows.get(selectedRun).details;
                detail.open = true;
                detail.querySelector("summary").focus();
                detail.scrollIntoView({ block: "center" });
            }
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
        element("branch").addEventListener("change", () => {
            for (const target of editor.querySelectorAll("[data-target]")) setTargetOptions(target, "");
        });
        element("add-step").addEventListener("click", () => {
            const kind = addStep();
            labelSteps();
            kind.focus();
        });
        for (const starter of element("starters").querySelectorAll("[data-sequence]"))
            starter.addEventListener("click", () => useSequence(starter.dataset.sequence.split(" ")));
        function updateReview(event) {
            // Rebuild after select handlers run. Text changes already applied on input must
            // not replace a review button when the text field blurs on its way to that button.
            const onChange = event.target.tagName === "SELECT" || event.target.type === "checkbox";
            if ((event.type === "change") !== onChange || event.target.matches("[data-kind]")) return;
            if (event.target === element("confirm")) {
                element("save-error").textContent = "";
                return;
            }
            if (event.target.closest(".automation-steps")) editedSteps = true;
            review();
        }
        editor.addEventListener("input", updateReview);
        editor.addEventListener("change", updateReview);
        editor.addEventListener("invalid", event => {
            const field = event.target;
            const row = field.closest(".automation-editor-step");
            const where = row ? `Step ${[...row.parentElement.children].indexOf(row) + 1} · ` : "";
            if (!element("save-error").textContent)
                element("save-error").textContent = where + (field === element("confirm")
                    ? "Review and confirm the highlighted action before enabling this rule." : field.validationMessage);
        }, true);
        editor.addEventListener("submit", save);
    }
    void refresh();
    window.setInterval(() => void refresh(), 3000);
})();
