# Local multiplayer streaming

Open **Streaming** to watch and control up to four local Windows players. The browser connects to each player over WebRTC. The game still uses its own multiplayer transport.

## Start a playtest

1. Choose a successful streaming build. With one compatible build, the page selects it for you. If no build is available, copy the sample arena command on the page or create a Windows 64-bit player with the PlaytestOps runtime in **Builds**.
2. Choose a single player or a host and one to three clients. Local multiplayer requires a build that advertises the KCP arena adapter. For a [Steam build](steam-streaming.md), choose one available Sandboxie box per client. Sign in with different accounts outside PlaytestOps. **Check Steam again** refreshes availability.
3. Expand **Capture settings** to change resolution or enable the input-to-video marker. Try **540p** if four simultaneous players strain the host. Each feed keeps the selected capture resolution when the dashboard resizes.
4. Select **Start streams**. Wait until the player tiles show video and **Click to control**. A running load or soak test owns the same local runner. Follow the link to its report and wait for cleanup before starting another session.

A link like `/Streaming?buildId=<build-id>&players=2` preselects a build and player count. Opening the URL never launches a player. The page blocks launch if a requested build is unavailable.

## Control players

- Click a video, or focus it with Tab and press Enter. The activation click requests control. Subsequent clicks reach the game. Only one player receives input at a time.
- Press **Esc** to release input. For a game requesting mouse look, this also unlocks the cursor. If the browser denies mouse lock, retry by clicking the player.
- Choose **Focus view** to enlarge the selected player while keeping the others visible. Click a neighboring view to switch. **Theater** hides the surrounding dashboard and the lower activity panels. After releasing control, press **Esc** again to leave theater.
- Use **Connect viewers** after a page reload. **Reconnect viewers** retries disconnected streams without restarting healthy players. If another tab has the viewer, close it and refresh.
- **Stop session** closes all players and restores the launch form. Navigating away releases browser input and leaves the session running.

## Investigate delays

| Measurement | Where to look | What it measures |
| --- | --- | --- |
| Game RTT | KCP client heading or **Game network latency (KCP)** | Measured round-trip time between a client and host. The compact heading only appears when space and a current sample are available. |
| Input RTT | **Metrics** | Time from browser input until the player acknowledges it. |
| Input to video | **Metrics** | Time until a corresponding marked frame is visible. Enable the marker before launch. Missing samples remain unavailable. |

In [Game network latency (KCP)](latency-inducer.md), choose a preset or enter a minimum and maximum added round-trip delay in milliseconds. **Apply** submits that range for the clients. Wait for confirmation and compare the target with measured game RTT. **Reset** removes the added delay. The host and WebRTC video transport are unaffected.

## Reproduce the UI checks

Run the streaming checks from the repository root with Node.js and PowerShell.

```powershell
Get-ChildItem Tools/UiVerification/streaming-*-checks.cjs | ForEach-Object {
    node $_.FullName
    if ($LASTEXITCODE -ne 0) { throw "Streaming check failed" }
}
```

For the browser pass, use an isolated local dashboard, an installed Playwright CLI and Chromium. Replace the port below with that dashboard's port. Run from the repository root.

```powershell
$env:PLAYWRIGHT_CLI_SESSION = 'streaming-workspace'
try {
    playwright-cli open http://127.0.0.1:5447/Streaming
    playwright-cli run-code --filename=Tools/UiVerification/streaming-workspace-fixture.js
} finally {
    playwright-cli close
}
```

The fixture serves simulated streaming API responses, signaling and canvas players to a temporary page. Four browser WebRTC connections carry the video and input. The checks cover player switching, reconnection, controls, layout, delay drafts and disabled-start recovery. Screenshots are saved in `output/playwright/`. This verifies the dashboard and browser transport only. Run a separate Unity playtest for game behavior, Steam authentication, KCP delay accuracy and latency measurements.

## Verify the sample with Unity players

The optional live script launches actual players. Use a dedicated dashboard started with `.\Start-PlaytestOps.ps1 -Demo -Port 5287` and no other active session. Open the generated Streaming URL in Playwright, retaining its build ID. Set `players` to 2, 3 or 4. For example, from the repository root run the following after replacing the sample URL.

```powershell
$env:PLAYWRIGHT_CLI_SESSION = 'arena-live'
$url = 'http://localhost:5287/Streaming?buildId=<build-id>&players=2'
try {
    playwright-cli open $url
    playwright-cli resize 1440 900
    playwright-cli run-code --filename=Tools/UiVerification/streaming-arena-live.js
} finally {
    playwright-cli close
}
```

The script requires the KCP-only PlaytestOps Arena sample. It enables diagnostics, starts players at 960 × 540, waits for game readiness and sends a **W** press and release to each player separately. It checks the input sequence and acknowledgements, saves grid, focus and metrics screenshots, and stops the group it started. Acknowledgements confirm input delivery. Verify the resulting game movement separately. The reported input RTT and any marker samples are a quick smoke check only.
