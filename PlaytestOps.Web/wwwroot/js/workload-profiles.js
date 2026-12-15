(() => {
    "use strict";
    const bar = document.querySelector(".profile-bar");
    const picker = document.getElementById("profile-choice");
    const build = document.getElementById("BuildId");
    if (!bar || !picker || !build || !build.form) return;

    const applied = Array.from(picker.options).find(option => option.defaultSelected)?.value ?? "";
    const actions = Array.from(build.form.querySelectorAll("button[type=submit]"))
        .map(button => ({ button, disabled: button.disabled }));
    function update() {
        const pending = picker.value !== applied;
        bar.querySelector(".profile-pending").hidden = !pending;
        for (const action of actions) action.button.disabled = pending || action.disabled;
        // Applying or removing a profile submits its own form. Keep the selected artifact.
        bar.querySelectorAll('input[name="buildId" i]').forEach(field => { field.value = build.value; });
    }
    picker.addEventListener("change", update);
    build.addEventListener("change", update);
    window.addEventListener("pageshow", update);
    update();
})();
