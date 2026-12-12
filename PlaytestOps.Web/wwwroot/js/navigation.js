(function () {
    "use strict";
    const toggle = document.getElementById("dashboard-menu");
    const navigation = document.getElementById("dashboard-navigation");
    const compact = window.matchMedia("(max-width: 959px)");
    function setOpen(open) {
        toggle.setAttribute("aria-expanded", String(open));
        navigation.hidden = compact.matches && !open;
    }
    function matchViewport() {
        toggle.hidden = !compact.matches;
        if (compact.matches && navigation.contains(document.activeElement)) toggle.focus();
        setOpen(false);
    }
    toggle.addEventListener("click", () => setOpen(navigation.hidden));
    document.addEventListener("keydown", event => {
        if (event.key === "Escape" && compact.matches && !navigation.hidden) {
            setOpen(false);
            toggle.focus();
        }
    });
    compact.addEventListener("change", matchViewport);
    matchViewport();
})();
