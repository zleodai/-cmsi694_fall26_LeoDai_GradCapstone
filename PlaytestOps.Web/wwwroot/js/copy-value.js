(function () {
    "use strict";

    // The offline test panel can return after a Unity script reload.
    function enableCopy(root) {
        if (!navigator.clipboard?.writeText) return;
        root.querySelectorAll("[data-copy-id][hidden]").forEach(button => {
            const value = document.getElementById(button.dataset.copyId);
            const status = document.getElementById("copy-status");
            if (!value || !status) return;
            button.hidden = false;
            let reset;
            const label = button.textContent;
            button.addEventListener("click", async () => {
                clearTimeout(reset);
                try {
                    await navigator.clipboard.writeText(value.textContent.trim());
                    status.classList.add("visually-hidden");
                    status.textContent = button.getAttribute("aria-label") + " succeeded.";
                    button.textContent = "Copied";
                    reset = setTimeout(() => { button.textContent = label; }, 2000);
                } catch {
                    const selection = window.getSelection();
                    const range = document.createRange();
                    range.selectNodeContents(value);
                    selection.removeAllRanges();
                    selection.addRange(range);
                    status.classList.remove("visually-hidden");
                    status.textContent = "The text is selected. Use your keyboard to copy it.";
                }
            });
        });
    }
    enableCopy(document);
    document.addEventListener("htmx:afterSwap", event => enableCopy(event.detail.target));
})();
