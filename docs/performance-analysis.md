# Reading a performance result

Start with the workload, the observed player counts, the verdict and the cleanup receipt. A run can reach the last stage and still fail. **Released** means the owned processes were cleaned up. It says nothing about gameplay quality.

## Reproduce a useful comparison

1. Run **Try-Arena.cmd**. Stop any live stream. In **Load tests**, select the Arena build. Use `4, 8` with a 20-second hold, 10 seconds to settle, four arrivals per batch and the default seed. Leave rendering off.
2. Save the settings as **Arena smoke**. Start the test, wait for cleanup and open the player details for each stage.
3. To exercise a negative control, use the same settings on the same build and set **minimum server tick rate** to **1000**. Save under a different name. A healthy Arena with a lower observed tick rate should now fail. Confirm that the report identifies the measured rate, its limit and the affected stage. Restore the original profile.
4. For a stability check, open **Soak tests**. Use two players for five minutes with rendering off. Select a finding's **Inspect** link to see the player, time window, nearby log entries and graphs. After the test, open **History** and filter by activity or result.
5. Compare under the same machine load and graphics settings. The one-minute and five-minute checks establish basic behavior. A memory investigation needs a substantially longer interval.

The sample generates real inputs through its game-specific Mirror integration. Other games need a matching activity driver, readiness signal and measurement contract. A successful player build alone cannot establish those capabilities.

## Load tests

The default ramp is **4 → 8 → 16 → 32**. Add 64 or higher only where the build, available memory and operating conditions allow. The playable host counts toward every target. The launcher's configured capacity is an upper bound for that build. Only measured stages count as verified.

| Reading | How to use it |
| --- | --- |
| Connected, sustained, passing | Check the highest roster reached, the highest held across the measurement period, and the highest that also met the quality limits. Investigate the first shortfall. |
| Attempts and confirmations | Low attempts point to the machine or driver supplying insufficient work. Healthy attempts with low confirmation warrant a look at the network, server and game logic. Inspect the slowest player and the weakest window. |
| Client p95 RTT | Each client has its own game-network measurement. Check the worst client. Video latency and input acknowledgements belong to the streaming report. |
| Server tick and update duration | Unexpected tick loss can precede disconnects. The sampled network update time covers Mirror work, not every frame cost. |
| CPU, private memory and machine headroom | CPU is a share of machine capacity. Compare process memory with the available system RAM and commit headroom before increasing the target. |

The initial load limits require at least 15 confirmed inputs per player per second, 95% acceptance, a minimum server tick rate of 45 and a per-client p95 RTT of at most 150 ms. The report includes the settings actually used. A lack of telemetry, counter reset or incomplete observation window cannot establish a passing stage. The automation gate also checks raw samples for each target and rejects game errors.

**Attribution matters.** Server, load generators and dashboard share the machine. An admission stop due to memory, a low offered rate or a build's configured limit is evidence about that test environment. A drop in server tick rate alone cannot determine a server ceiling on this topology. Record the highest passing target and leave the ceiling unknown until a repeatable, isolated test identifies it. [Load-test setup and export](load-testing.md)

## Soak tests

New runs collect one reading per second per participant. The default policy checks CPU, private memory, server-confirmed activity, client p95 RTT, errors and departures. It requires at least 90% coverage per required metric and also checks continuous gaps. Missing data produces an evidence gap even if an overall average looks healthy. The host has a local connection and has no client RTT requirement.

- After the initial 30-second warmup, compare net private memory growth, peak usage and the fitted trend in MiB/min. Sustained growth warrants a longer repeat and a Unity Profiler investigation. Process counters cannot identify the allocating asset or establish a leak.
- A CPU or memory excursion should be read with its duration. Inspect the time around it. The default activity minimum is 10 confirmed inputs per second and the activity stall window is 30 seconds.
- Check p95 and p99 RTT separately. A small number of very slow samples can be hidden by the mean. The default p95 limit is 250 ms.
- A run with observed violations fails. A run with insufficient evidence cannot qualify a promotion. Older reports remain available with the evidence their original version recorded. Rerun an older workload to obtain current checks.

## Saved profiles and release gates

Profiles store the schedule, seed, graphics choice, timing and limits. Build identity and execution machine come from each new run. A branch rule copies its selected profile. Editing or removing a library entry does not rewrite a queued run. Save a new version and update the rule deliberately.

A release check requires a completed passing workload, the requested stages or participants, recorded samples, zero game errors and confirmed cleanup. Keep branch promotion disabled for demonstrations on a real project. Use a dedicated test repository when demonstrating a merge.
