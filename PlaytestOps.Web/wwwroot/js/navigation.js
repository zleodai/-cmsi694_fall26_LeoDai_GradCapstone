(function () {
    "use strict";

    const root = document.documentElement;
    const menu = document.getElementById("dashboard-menu");
    const navigation = document.getElementById("dashboard-navigation");
    const collapse = document.getElementById("collapse-sidebar");
    const compact = window.matchMedia("(max-width: 959px)");
    let collapsed = false;
    try {
        collapsed = localStorage.getItem("playtestops.sidebar") === "collapsed";
    } catch { /* A private session can still toggle the sidebar. */ }

    function setMenu(open) {
        menu.setAttribute("aria-expanded", String(open));
        navigation.hidden = compact.matches && !open;
    }

    function matchViewport() {
        menu.hidden = !compact.matches;
        collapse.hidden = compact.matches;
        if (compact.matches && navigation.contains(document.activeElement)) menu.focus();
        root.toggleAttribute("data-sidebar-collapsed", collapsed && !compact.matches);
        collapse.setAttribute("aria-expanded", String(!collapsed));
        collapse.title = collapsed ? "Expand sidebar" : "Collapse sidebar";
        collapse.setAttribute("aria-label", collapse.title);
        setMenu(false);
    }

    collapse.addEventListener("click", () => {
        collapsed = !collapsed;
        matchViewport();
        try {
            localStorage.setItem("playtestops.sidebar", collapsed ? "collapsed" : "expanded");
        } catch { /* The preference lasts until navigation. */ }
    });
    menu.addEventListener("click", () => setMenu(navigation.hidden));
    compact.addEventListener("change", matchViewport);
    matchViewport();

    const open = document.getElementById("open-jump");
    const dialog = document.getElementById("jump-dialog");
    const filter = document.getElementById("jump-filter");
    const links = dialog.querySelector(".jump-links");
    const empty = document.getElementById("jump-empty");

    // Use the server-rendered navigation so routes, names and icons never diverge.
    const pages = [...navigation.querySelectorAll("a[href]")].map(link => {
        const row = link.cloneNode(true);
        const group = document.createElement("small");
        group.textContent = link.closest(".dashboard-nav-group").querySelector(".dashboard-nav-label").textContent;
        row.append(group);
        links.append(row);
        return row;
    });

    function restrictPages() {
        const query = filter.value.trim().toLowerCase();
        for (const page of pages) page.hidden = !page.textContent.toLowerCase().includes(query);
        empty.hidden = pages.some(page => !page.hidden);
        links.scrollTop = 0;
    }

    function jump() {
        document.dispatchEvent(new Event("playtestops:open-jump"));
        setMenu(false);
        filter.value = "";
        restrictPages();
        dialog.showModal();
        filter.focus();
    }

    open.hidden = typeof dialog.showModal !== "function";
    if (navigator.platform?.includes("Mac")) open.querySelector("kbd").textContent = "⌘ K";
    open.addEventListener("click", jump);
    document.getElementById("close-jump").addEventListener("click", () => dialog.close());
    filter.addEventListener("input", restrictPages);
    dialog.addEventListener("click", event => {
        if (event.target === dialog) dialog.close();
    });
    dialog.addEventListener("keydown", event => {
        const matches = pages.filter(page => !page.hidden);
        if (event.key === "Enter" && event.target === filter) {
            event.preventDefault();
            matches[0]?.click();
        }
        if (event.key !== "ArrowDown" && event.key !== "ArrowUp") return;
        event.preventDefault();
        const index = matches.indexOf(document.activeElement);
        if (event.key === "ArrowDown") (matches[index + 1] ?? filter).focus();
        else (index < 0 ? matches.at(-1) ?? filter : matches[index - 1] ?? filter).focus();
    });
    document.addEventListener("keydown", event => {
        if (event.defaultPrevented || event.isComposing || document.pointerLockElement) return;
        if (event.key === "Escape" && compact.matches && !navigation.hidden) {
            setMenu(false);
            menu.focus();
        }
        if (open.hidden || window.playtestopsStreaming?.controlledInstanceId
            || !(event.ctrlKey || event.metaKey) || event.key?.toLowerCase() !== "k"
            || event.altKey || event.shiftKey || event.target.closest?.("input, textarea, select, [contenteditable], video")) return;
        event.preventDefault();
        if (dialog.open) dialog.close();
        else if (!document.querySelector("dialog[open]")) jump();
    });
})();
