(function () {
    "use strict";
    if (!navigator.clipboard?.writeText) return;
    const status = document.getElementById("copy-status");
    document.querySelectorAll("[data-copy-id]").forEach(button => {
        const value = document.getElementById(button.dataset.copyId);
        button.hidden = false;
        button.addEventListener("click", async () => {
            try {
                await navigator.clipboard.writeText(value.textContent.trim());
                status.textContent = button.getAttribute("aria-label") + " succeeded.";
                button.textContent = "Copied";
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
})();
