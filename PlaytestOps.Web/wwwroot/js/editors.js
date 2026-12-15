(function () {
    "use strict";
    const waiting = document.getElementById("pairing-active");
    if (!waiting) return;
    const expires = Number(waiting.dataset.expires);
    const remaining = document.getElementById("pairing-remaining");
    const feedback = document.getElementById("pairing-feedback");

    function countdown() {
        const seconds = Math.ceil((expires - Date.now()) / 1000);
        if (seconds <= 0) {
            waiting.hidden = true;
            feedback.textContent = "This code expired. Generate a new code to continue.";
            clearInterval(clock);
            return;
        }
        remaining.textContent = Math.floor(seconds / 60) + ":" + String(seconds % 60).padStart(2, "0") + " left";
    }

    // Only poll the local, credential-free socket status while a code is on screen.
    async function waitForEditor() {
        if (waiting.hidden || Date.now() >= expires) return;
        if (!document.hidden) {
            try {
                const response = await fetch(waiting.dataset.check, { cache: "no-store" });
                if (!response.ok) throw new Error();
                const result = await response.json();
                if (result.connected) {
                    location.replace(waiting.dataset.return);
                    return;
                }
                if (!waiting.hidden) feedback.textContent = "Waiting for Unity to connect…";
            } catch {
                if (!waiting.hidden) feedback.textContent = "Couldn't check the connection. Refresh connections after pairing.";
            }
        }
        setTimeout(waitForEditor, 2500);
    }

    const clock = setInterval(countdown, 1000);
    countdown();
    waitForEditor();
})();
