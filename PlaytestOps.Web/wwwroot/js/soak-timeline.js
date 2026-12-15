(() => {
    "use strict";

    const root = document.getElementById("soak-timeline");
    if (!root) return;
    const control = id => document.getElementById("soak-" + id);
    const player = control("player");
    const zoom = control("zoom");
    const scrub = control("scrub");
    const play = control("play");
    const live = control("live");
    const unavailable = "—";
    const formatter = new Intl.NumberFormat(undefined, { maximumFractionDigits: 2 });
    const utcTime = new Intl.DateTimeFormat(undefined, {
        timeZone: "UTC", hourCycle: "h23", hour: "2-digit", minute: "2-digit", second: "2-digit", fractionalSecondDigits: 3
    });

    const metrics = [
        { id: "cpu", name: "CPU", unit: "%", description: "Share of machine CPU", fields: ["cpuPercent"], colors: ["--soak-cpu"] },
        { id: "memory", name: "Memory", unit: "MiB", description: "Private · Working set (dashed)", fields: ["privateMiB", "workingSetMiB"], colors: ["--soak-memory", "--soak-working"] },
        { id: "inputs", name: "Confirmed inputs", unit: "/s", description: "Rate between samples", fields: ["inputRate"], colors: ["--accent"] },
        { id: "gpu", name: "GPU", unit: "%", description: "Busiest player GPU engine", fields: ["gpuPercent"], colors: ["--soak-gpu"] },
        { id: "rtt", name: "Ping", unit: "ms", description: "Game round-trip time", fields: ["gameRttMs"], colors: ["--soak-rtt"] }
    ];

    let samples = [];
    let duration = 0;
    let cadence = 1;
    let cursor = 0;
    let windowStart = 0;
    let sampleVersion = 0;
    let lastSequence = -1;
    let graphicsEnabled = false;
    let isActive = false;
    let follow = true;
    let loaded = false;
    let sampleRequest;
    let poll;
    let playback;
    let framePending = false;

    const finite = Number.isFinite;
    const clamp = (n, lo, hi) => Math.min(hi, Math.max(lo, n));
    function formatTime(seconds) {
        const total = Math.max(0, Math.floor(seconds));
        const hours = Math.floor(total / 3600);
        const minutes = Math.floor(total / 60) % 60;
        const pad = n => String(n).padStart(2, "0");
        return (hours ? hours + ":" : "") + pad(minutes) + ":" + pad(total % 60);
    }
    function formatUtc(utc) {
        const date = new Date(utc);
        return utc && !Number.isNaN(date.getTime()) ? utcTime.format(date) + " UTC" : "";
    }
    function reading(value, unit) {
        return finite(value) ? formatter.format(value) + (unit === "%" ? "%" : " " + unit) : unavailable;
    }
    function node(tag, className, text) {
        const element = document.createElement(tag);
        if (className) element.className = className;
        if (text !== undefined) element.textContent = text;
        return element;
    }
    function lowerBound(time) {
        let lo = 0;
        let hi = samples.length;
        while (lo < hi) {
            const mid = (lo + hi) >>> 1;
            if (samples[mid].elapsedSeconds < time) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
    function nearest(time) {
        const next = lowerBound(time);
        const before = samples[next - 1];
        const after = samples[next];
        const closest = before && (!after || time - before.elapsedSeconds <= after.elapsedSeconds - time) ? before : after;
        return closest && Math.abs(closest.elapsedSeconds - time) <= cadence * .7 ? closest : null;
    }
    function visibleSpan() {
        return Math.min(duration, Number(zoom.value) || duration);
    }
    function centerWindow() {
        const span = visibleSpan();
        windowStart = clamp(cursor - span / 2, 0, Math.max(0, duration - span));
    }
    function scheduleDraw() {
        if (framePending) return;
        framePending = true;
        requestAnimationFrame(() => {
            framePending = false;
            draw();
        });
    }
    function stopPlaying() {
        if (playback) cancelAnimationFrame(playback);
        playback = null;
        play.textContent = "Play replay";
    }
    function seek(seconds, manual = true) {
        if (manual) { follow = false; stopPlaying(); }
        cursor = clamp(seconds, 0, duration);
        const span = visibleSpan();
        if (!Number(zoom.value) || cursor < windowStart || cursor > windowStart + span) centerWindow();
        scheduleDraw();
        queueLogs();
    }

    const charts = metrics.map(metric => {
        const card = node("article", "soak-chart");
        card.dataset.metric = metric.id;
        const head = node("div", "soak-chart-head");
        const title = node("h3", "", metric.name);
        const value = node("span", "soak-chart-value", unavailable);
        head.append(title, value);
        const plot = node("div", "soak-plot");
        const canvas = node("canvas");
        canvas.setAttribute("aria-label", metric.name + " over the selected time window");
        canvas.setAttribute("role", "img");
        const empty = node("span", "soak-chart-empty");
        plot.append(canvas, empty);
        const footer = node("footer");
        const description = node("span", "", metric.description);
        const peak = node("button", "soak-peak");
        peak.type = "button";
        peak.hidden = true;
        footer.append(description, peak);
        const rise = metric.id === "memory" ? node("button", "soak-peak") : null;
        if (rise) {
            rise.type = "button"; rise.hidden = true;
            footer.append(rise);
        }
        card.append(head, plot, footer);
        control("charts").append(card);
        const chart = { metric, card, canvas, empty, peak, rise, value, geometry: null };
        if (metric.id === "memory") {
            const selector = node("select", "form-select soak-memory-series");
            selector.id = "soak-memory-series";
            selector.setAttribute("aria-label", "Memory series");
            selector.add(new Option("Both series", "both"));
            selector.add(new Option("Private memory", "private"));
            selector.add(new Option("Working set", "working"));
            const heading = node("div", "soak-series-heading");
            title.replaceWith(heading);
            heading.append(title, selector);
            selector.addEventListener("change", () => {
                const mode = selector.value;
                card.dataset.series = mode;
                const index = mode === "working" ? 1 : 0;
                chart.metric = mode === "both" ? metric :
                    { ...metric, fields: [metric.fields[index]], colors: [metric.colors[index]] };
                description.textContent = mode === "both" ? metric.description : selector.selectedOptions[0].text;
                chart.cacheKey = null;
                scheduleDraw();
            });
        }
        peak.addEventListener("click", () => {
            if (chart.geometry?.peakSample) seek(chart.geometry.peakSample.elapsedSeconds);
        });
        rise?.addEventListener("click", () => seek(chart.geometry.riseSample.elapsedSeconds));
        function pointAt(event) {
            const geometry = chart.geometry;
            if (!geometry) return;
            const bounds = canvas.getBoundingClientRect();
            const progress = clamp((event.clientX - bounds.left - geometry.left) / geometry.plotWidth, 0, 1);
            seek(windowStart + progress * visibleSpan());
        }
        canvas.addEventListener("pointerdown", event => {
            if (!event.isPrimary || event.button !== 0) return;
            canvas.setPointerCapture(event.pointerId);
            pointAt(event);
        });
        canvas.addEventListener("pointermove", event => {
            if (canvas.hasPointerCapture(event.pointerId)) pointAt(event);
        });
        return chart;
    });

    // Use original extrema in each screen column, preserving narrow spikes and gaps even at a full-run zoom.
    function trace(points, field, x, y) {
        const path = new Path2D();
        let bucket = [], column, previous, penDown = false;
        function flush() {
            if (!bucket.length) return;
            const low = bucket.reduce((a, b) => a[field] <= b[field] ? a : b);
            const high = bucket.reduce((a, b) => a[field] >= b[field] ? a : b);
            const ordered = [...new Set([bucket[0], low, high, bucket[bucket.length - 1]])]
                .sort((a, b) => a.elapsedSeconds - b.elapsedSeconds);
            for (const row of ordered) {
                const xx = x(row.elapsedSeconds), yy = y(row[field]);
                if (penDown) path.lineTo(xx, yy);
                else { path.moveTo(xx - .5, yy); path.lineTo(xx, yy); penDown = true; }
            }
            bucket = [];
        }
        for (const row of points) {
            if (!finite(row[field]) || (previous && row.elapsedSeconds - previous.elapsedSeconds > cadence * 2.1)) {
                flush(); penDown = false;
            }
            if (finite(row[field])) {
                const nextColumn = Math.floor(x(row.elapsedSeconds));
                if (column !== nextColumn) flush();
                column = nextColumn;
                bucket.push(row);
            }
            previous = row;
        }
        flush();
        return path;
    }
    function plotGeometry(chart, width, height, span) {
        const { fields, id } = chart.metric;
        const first = lowerBound(windowStart);
        const beyond = lowerBound(windowStart + span);
        const points = samples.slice(first, beyond + (samples[beyond]?.elapsedSeconds === windowStart + span ? 1 : 0));
        let min = Infinity, max = -Infinity, peakSample = null, riseSample = null, riseMiB = 0;
        let previous;
        for (const point of points) {
            for (const field of fields) {
                if (!finite(point[field])) continue;
                min = Math.min(min, point[field]); max = Math.max(max, point[field]);
            }
            if (finite(point[fields[0]]) && (!peakSample || (id === "inputs"
                ? point[fields[0]] < peakSample[fields[0]] : point[fields[0]] > peakSample[fields[0]]))) peakSample = point;
            const field = fields[0];
            if (id === "memory" && finite(previous?.[field]) && finite(point[field])
                && point.elapsedSeconds - previous.elapsedSeconds <= 2.1 * cadence) {
                const gain = point[field] - previous[field];
                if (gain > riseMiB) { riseSample = point; riseMiB = gain; }
            }
            previous = point;
        }
        const left = 39, right = width - 4, top = 8, bottom = height - 20;
        const lower = id === "memory" && finite(min) ? Math.max(0, Math.floor(min - Math.max(1, (max - min) * .08))) : 0;
        const upper = finite(max) ? Math.max(lower + 1, Math.ceil(max + (max - lower) * .05)) : 1;
        const plotWidth = Math.max(1, right - left);
        const x = secs => left + (secs - windowStart) / (span || 1) * plotWidth;
        const y = val => bottom - (val - lower) / (upper - lower) * (bottom - top);
        return { width, height, left, right, top, bottom, upper, lower, x, y, plotWidth, peakSample, riseSample, riseMiB,
            hasData: finite(max), paths: fields.map(field => trace(points, field, x, y)) };
    }
    function emptyReason(metric) {
        if (!samples.length) return loaded ? isActive ? "Waiting for samples" : "No samples recorded" : "Loading samples…";
        if (metric.id === "rtt" && player.value === "0") return "Local host · no network round trip";
        if (metric.id === "gpu") return graphicsEnabled ? "GPU counters unavailable in this window" : "Headless run · no rendered GPU samples";
        return "No readings in this window";
    }
    function drawChart(chart, sample, styles, span) {
        const { metric, canvas } = chart;
        chart.card.hidden = metric.id === "gpu" && loaded && !graphicsEnabled;
        const width = canvas.clientWidth, height = canvas.clientHeight;
        if (width < 1) return;
        const ratio = window.devicePixelRatio || 1;
        if (canvas.width !== Math.round(width * ratio) || canvas.height !== Math.round(height * ratio)) {
            canvas.width = Math.round(width * ratio); canvas.height = Math.round(height * ratio);
        }
        const cacheKey = [sampleVersion, width, height, windowStart, span].join(":");
        if (chart.cacheKey !== cacheKey) {
            chart.cacheKey = cacheKey;
            chart.geometry = plotGeometry(chart, width, height, span);
        }
        const g = chart.geometry;
        chart.peak.hidden = !g.peakSample;
        const memoryField = metric.fields[0] === "workingSetMiB" ? "working set" : "private";
        if (chart.rise) {
            chart.rise.hidden = !g.riseSample;
            if (g.riseSample) {
                chart.rise.textContent = "Largest " + memoryField + " rise +" + reading(g.riseMiB, "MiB") + " at " + formatTime(g.riseSample.elapsedSeconds);
                chart.rise.title = "Jump to the largest increase between consecutive " + memoryField + " readings in this window";
            }
        }
        if (g.peakSample) {
            const name = metric.id === "memory" ? "Peak " + memoryField : metric.id === "inputs" ? "Lowest" : "Peak";
            chart.peak.textContent = name + " " + reading(g.peakSample[metric.fields[0]], metric.unit) + " at " + formatTime(g.peakSample.elapsedSeconds);
            chart.peak.title = "Jump to the " + (metric.id === "inputs" ? "lowest " : "highest ") +
                (metric.id === "memory" ? memoryField : metric.name) + " reading in this window";
        }
        const values = metric.fields.map(field => reading(sample?.[field], metric.unit));
        chart.value.textContent = metric.id === "memory" ? metric.fields.map((field, index) =>
            (field === "privateMiB" ? "Private " : "Working set ") + values[index]).join(" · ") : values[0];
        chart.empty.hidden = g.hasData;
        if (!g.hasData) chart.empty.textContent = emptyReason(metric);
        const ctx = canvas.getContext("2d");
        ctx.setTransform(ratio, 0, 0, ratio, 0, 0); ctx.clearRect(0, 0, width, height);
        ctx.font = "11px system-ui";
        ctx.lineWidth = 1;
        for (const portion of [0, .5, 1]) {
            const val = g.lower + (g.upper - g.lower) * portion;
            const y = g.y(val);
            ctx.strokeStyle = styles.getPropertyValue("--border");
            ctx.beginPath(); ctx.moveTo(g.left, y); ctx.lineTo(g.right, y); ctx.stroke();
            if (g.hasData && portion !== .5) {
                ctx.fillStyle = styles.getPropertyValue("--text-muted");
                ctx.textAlign = "right"; ctx.fillText(formatter.format(val), g.left - 5, y + 4);
            }
        }
        g.paths.forEach((path, i) => {
            ctx.strokeStyle = styles.getPropertyValue(metric.colors[i]); ctx.lineWidth = 1.8;
            ctx.setLineDash(i === 1 ? [4, 3] : []); ctx.stroke(path);
        });
        ctx.setLineDash([]);
        if (duration > 0 && cursor >= windowStart && cursor <= windowStart + span) {
            const xx = g.x(cursor);
            ctx.lineWidth = 1; ctx.strokeStyle = styles.getPropertyValue("--text-muted");
            ctx.beginPath(); ctx.moveTo(xx, g.top); ctx.lineTo(xx, g.bottom); ctx.stroke();
            metric.fields.forEach((field, i) => {
                if (!finite(sample?.[field]) || sample.elapsedSeconds < windowStart || sample.elapsedSeconds > windowStart + span) return;
                ctx.fillStyle = styles.getPropertyValue(metric.colors[i]);
                ctx.beginPath(); ctx.arc(g.x(sample.elapsedSeconds), g.y(sample[field]), 2.8, 0, Math.PI * 2); ctx.fill();
            });
        }
        ctx.fillStyle = styles.getPropertyValue("--text-muted"); ctx.textAlign = "left";
        ctx.fillText(formatTime(windowStart), g.left, height - 2); ctx.textAlign = "right";
        ctx.fillText(formatTime(windowStart + span), g.right, height - 2);
    }
    function draw() {
        const sample = nearest(cursor);
        const span = visibleSpan();
        control("time").textContent = formatTime(cursor);
        const utc = control("utc");
        utc.textContent = sample ? "Sample " + formatUtc(sample.utc) : loaded ? "No sample at this time" : "";
        if (sample?.utc) utc.dateTime = sample.utc; else utc.removeAttribute("datetime");
        scrub.max = String(Math.ceil(duration));
        scrub.value = String(cursor);
        scrub.setAttribute("aria-valuetext", formatTime(cursor));
        scrub.disabled = play.disabled = duration <= 0;
        control("end").textContent = formatTime(duration);
        live.hidden = !isActive;
        live.textContent = follow ? "Following live" : "Follow live";
        live.setAttribute("aria-pressed", String(follow));
        control("window").textContent = "Graph range " + formatTime(windowStart) + " – " + formatTime(windowStart + span);
        const styles = getComputedStyle(root);
        charts.forEach(chart => drawChart(chart, sample, styles, span));
        const counters = [["activityCycles", "cycles"], ["acceptedInputs", "accepted inputs"], ["authoritativeShots", "confirmed shots"]];
        control("activity").textContent = sample ? "Gameplay at this sample · " +
            counters.map(([field, name]) => (finite(sample[field]) ? formatter.format(sample[field]) : unavailable) + " " + name).join(" · ") : "";
        highlightLog();
    }

    async function getJson(base, search, signal) {
        const url = new URL(base, location.href);
        for (const [key, value] of Object.entries(search)) url.searchParams.set(key, value);
        const response = await fetch(url, { signal, cache: "no-store", headers: { Accept: "application/json" } });
        if (!response.ok) throw new Error("Request failed (" + response.status + ")");
        return response.json();
    }
    async function refreshSamples(reset = false) {
        clearTimeout(poll);
        if (reset) {
            sampleRequest?.abort();
            samples = []; lastSequence = -1; sampleVersion++; loaded = false;
            control("data-status").textContent = "Loading measurements…";
            scheduleDraw();
        } else if (sampleRequest) return;
        const request = new AbortController();
        sampleRequest = request;
        const selected = player.value;
        try {
            let page;
            do {
                page = await getJson(root.dataset.samplesUrl, { playerIndex: selected, afterSequence: lastSequence }, request.signal);
                if (request !== sampleRequest) return;
                const incoming = page.samples;
                if (!Array.isArray(incoming) || (page.hasMore && (!incoming.length || incoming[incoming.length - 1].sequence <= lastSequence))) throw new Error("Invalid page");
                if (incoming.length) {
                    for (const row of incoming) {
                        const previous = samples.at(-1);
                        const elapsed = row.elapsedSeconds - previous?.elapsedSeconds;
                        if (elapsed > 0 && elapsed <= 2.1 * page.sampleSeconds && finite(row.acceptedInputs) &&
                            finite(previous.acceptedInputs) && row.acceptedInputs >= previous.acceptedInputs)
                            row.inputRate = (row.acceptedInputs - previous.acceptedInputs) / elapsed;
                        samples.push(row);
                    }
                    lastSequence = incoming.at(-1).sequence;
                    sampleVersion++;
                }
            } while (page.hasMore);
            const first = !loaded;
            loaded = true;
            duration = Math.max(0, Number(page.elapsedSeconds) || 0, samples.at(-1)?.elapsedSeconds || 0);
            cadence = Math.max(.1, Number(page.sampleSeconds) || 1);
            isActive = page.state !== "Finished";
            graphicsEnabled = page.graphicsEnabled === true;
            if (follow) cursor = duration;
            cursor = Math.min(cursor, duration);
            if (first || follow) centerWindow();
            control("data-status").textContent = samples.length ? samples.length.toLocaleString() + " samples · " + cadence + " s cadence" :
                isActive ? "Waiting for player measurements." : "No player measurements were recorded.";
            control("retry").hidden = true;
            scheduleDraw();
            queueLogs(false, isActive || first || previousActive);
            previousActive = isActive;
        } catch (err) {
            if (request.signal.aborted) return;
            control("data-status").textContent = samples.length ? "Couldn’t update measurements. Showing the loaded samples." : "Couldn’t load measurements.";
            control("retry").hidden = false;
        } finally {
            if (sampleRequest === request) {
                sampleRequest = null;
                if (isActive && !document.hidden) poll = setTimeout(refreshSamples, 5000);
            }
        }
    }
    let previousActive = false;

    let logRequest, logTimer, selectedLogQuery = "", scheduledLogQuery = "";
    let entries = [], failedLogPage = null;
    let newestEvent = 0, newestLog = 0;
    let refreshLogsAfterPage = false;
    const entryIds = new Set(), pendingLogPages = [];
    const logList = control("log-list"), logMore = control("more-logs");
    const logScope = control("log-scope"), logLevel = control("log-level");

    function logRange() {
        if (logScope.value === "all") return { from: 0, to: Math.ceil(duration), key: "all" };
        const start = Math.max(0, Math.floor(cursor / 10) * 10 - 10);
        return { from: start, to: Math.floor(cursor / 10) * 10 + 20, key: String(start) + "/" + Math.floor(cursor / 10) };
    }
    function highlightLog() {
        let nearestIndex = -1, distance = Infinity;
        entries.forEach((entry, index) => {
            const diff = Math.abs(cursor - entry.elapsedSeconds);
            if (diff < distance) { nearestIndex = index; distance = diff; }
        });
        for (const item of logList.querySelectorAll("[data-current]")) item.removeAttribute("data-current");
        if (distance <= cadence) logList.children[nearestIndex]?.setAttribute("data-current", "");
    }
    function logRows() {
        const fragment = document.createDocumentFragment();
        for (const entry of entries) {
            const row = node("li");
            const timestamp = node("button", "soak-entry-time", formatTime(entry.elapsedSeconds));
            timestamp.type = "button";
            timestamp.title = "Go to " + formatUtc(entry.utc);
            timestamp.addEventListener("click", () => seek(entry.elapsedSeconds));
            const severity = node("span", "soak-entry-severity", entry.severity);
            severity.dataset.level = entry.severity;
            const body = node("div", "soak-entry-body");
            const who = entry.playerIndex == null ? "Group" : entry.playerIndex === 0 ? "Host" : "Client " + entry.playerIndex;
            const context = [who, entry.kind, formatUtc(entry.utc)].filter(Boolean).join(" · ");
            const meta = node("span", "soak-entry-meta", context);
            meta.title = entry.timestampSource === "player" ? "Timestamp from the Unity player" : "Timestamp from PlaytestOps";
            body.append(meta, node("span", "soak-entry-message", entry.message));
            row.append(timestamp, severity, body);
            fragment.append(row);
        }
        logList.replaceChildren(fragment);
        highlightLog();
    }
    function queueLogs(immediate = false, refresh = false) {
        if (!loaded) return;
        const range = logRange();
        const key = [player.value, logLevel.value, range.key].join(":");
        control("log-window").textContent = logScope.value === "all"
            ? "All timestamps for this player and the group"
            : "Player and group entries from " + formatTime(range.from) + " to " + formatTime(Math.min(duration, range.to));
        const changed = key !== selectedLogQuery;
        if (changed) {
            logRequest?.abort();
            logRequest = null;
            clearTimeout(logTimer);
            selectedLogQuery = key;
            scheduledLogQuery = "";
            entries = []; entryIds.clear(); pendingLogPages.length = 0;
            newestEvent = newestLog = 0; failedLogPage = null; refreshLogsAfterPage = false;
            logList.replaceChildren(); logMore.hidden = true;
            control("log-status").textContent = "Loading logs…";
        }
        if (scheduledLogQuery === key) {
            refreshLogsAfterPage ||= refresh;
            return;
        }
        if (!changed && !refresh) return;
        scheduledLogQuery = key;
        logTimer = setTimeout(() => loadLogs(key, {
            fromSeconds: range.from, toSeconds: range.to, entireRun: logScope.value === "all",
            afterEvent: newestEvent, afterLog: newestLog, offset: 0
        }), immediate ? 0 : 130);
    }
    function logOrder(a, b) {
        // The server emits fixed-width UTC strings, preserving sub-millisecond source times.
        if (a.utc !== b.utc) return a.utc < b.utc ? -1 : 1;
        return a.source - b.source || a.sequence - b.sequence;
    }
    async function loadLogs(key, query) {
        const request = new AbortController();
        logRequest = request;
        scheduledLogQuery = key;
        logMore.disabled = true;
        try {
            const page = await getJson(root.dataset.logsUrl, {
                playerIndex: player.value, severity: logLevel.value, ...query
            }, request.signal);
            if (request.signal.aborted || selectedLogQuery !== key) return;
            const continuation = query.throughLog !== undefined;
            if (continuation) pendingLogPages.shift();
            else {
                newestEvent = page.snapshot.throughEvent;
                newestLog = page.snapshot.throughLog;
            }
            // On a long, noisy live run, keep the rows already being read. Later entries
            // remain pageable; newly received historical entries still appear in order.
            const deferLater = !continuation && entries.length >= 300 && logScope.value === "all";
            const lastVisible = entries.at(-1);
            let inserted = 0, deferred = false;
            for (const item of page.entries) {
                const id = item.source + ":" + item.sequence;
                if (entryIds.has(id)) continue;
                if (deferLater && logOrder(item, lastVisible) > 0) { deferred = true; continue; }
                entryIds.add(id);
                entries.push(item);
                inserted++;
            }
            if (deferred || page.hasMore) {
                const next = { ...query, ...page.snapshot, offset: deferred ? 0 : query.offset + page.entries.length };
                if (continuation) pendingLogPages.unshift(next);
                else pendingLogPages.push(next);
            }
            failedLogPage = null;
            if (inserted) { entries.sort(logOrder); logRows(); }
            const moreLogs = pendingLogPages.length > 0;
            control("log-status").textContent = entries.length ? entries.length + (moreLogs ? "+" : "") + (entries.length === 1 ? " entry" : " entries") :
                logScope.value === "all" ? "No matching entries were recorded for this player." : "No matching log entries near this time.";
            logMore.hidden = !moreLogs;
            logMore.textContent = "Load more entries";
        } catch (err) {
            if (request.signal.aborted) return;
            failedLogPage = query;
            control("log-status").textContent = "Couldn’t load log entries.";
            logMore.hidden = false;
            logMore.textContent = "Retry logs";
        } finally {
            if (logRequest === request) {
                logRequest = null;
                if (scheduledLogQuery === key) scheduledLogQuery = "";
                logMore.disabled = false;
                if (refreshLogsAfterPage) {
                    refreshLogsAfterPage = false;
                    queueLogs(true, true);
                }
            }
        }
    }
    logMore.addEventListener("click", () => {
        if (logRequest || scheduledLogQuery) return;
        const page = failedLogPage ?? pendingLogPages[0];
        if (page) loadLogs(selectedLogQuery, page);
    });
    logLevel.addEventListener("change", () => queueLogs(true));
    logScope.addEventListener("change", () => queueLogs(true));
    scrub.addEventListener("input", () => seek(Number(scrub.value)));
    zoom.addEventListener("change", () => { centerWindow(); scheduleDraw(); });
    live.addEventListener("click", () => {
        stopPlaying(); follow = !follow;
        if (follow) seek(duration, false);
        scheduleDraw();
    });
    play.addEventListener("click", () => {
        if (playback) { stopPlaying(); return; }
        follow = false;
        if (cursor >= duration) seek(0, false);
        play.textContent = "Pause replay";
        let prev = performance.now();
        function advance(now) {
            const elapsed = now - prev;
            if (elapsed >= 100) {
                seek(cursor + elapsed / 1000 * Number(control("speed").value), false);
                prev = now;
                if (cursor >= duration) { stopPlaying(); return; }
            }
            playback = requestAnimationFrame(advance);
        }
        playback = requestAnimationFrame(advance);
    });
    player.addEventListener("change", () => {
        stopPlaying(); logRequest?.abort(); clearTimeout(logTimer);
        entries = []; logList.replaceChildren();
        logMore.hidden = true;
        selectedLogQuery = scheduledLogQuery = "";
        control("log-status").textContent = "Loading logs…";
        refreshSamples(true);
    });
    control("retry").addEventListener("click", () => refreshSamples());
    document.addEventListener("visibilitychange", () => {
        if (document.hidden) { clearTimeout(poll); stopPlaying(); }
        else if (isActive || !loaded) refreshSamples();
    });
    new ResizeObserver(scheduleDraw).observe(control("charts"));
    new MutationObserver(scheduleDraw).observe(document.documentElement, { attributes: true, attributeFilter: ["data-theme"] });
    function selectEvidence(query) {
        const linkedPlayer = query.get("playerIndex");
        if (!Array.from(player.options).some(option => option.value === linkedPlayer)) return false;
        player.value = linkedPlayer;
        const at = Number(query.get("at"));
        if (query.has("at") && finite(at) && at >= 0) {
            follow = false;
            cursor = at;
            zoom.value = "60";
            logScope.value = "near";
        }
        return true;
    }
    // The report is periodically replaced by HTMX. Delegation keeps newly rendered links active.
    document.addEventListener("click", event => {
        const link = event.target.closest("a[data-soak-jump]");
        if (!link || event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.altKey || event.shiftKey || event.metaKey) return;
        if (!selectEvidence(new URL(link.href).searchParams)) return;
        event.preventDefault();
        player.dispatchEvent(new Event("change"));
        root.tabIndex = -1;
        root.focus({ preventScroll: true });
        root.scrollIntoView({ block: "start" });
    });
    selectEvidence(new URLSearchParams(location.search));
    refreshSamples(true);
})();
