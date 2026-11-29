# Multiplayer load testing

Import **PlaytestOps KCP Arena Load** from the runtime package’s Samples tab into PlaytestOps Test. Build the Windows KCP profile with ArenaLobby first and ArenaGame enabled. The build’s load capability determines whether it appears under **Load Testing** in the dashboard, and the advertised maximum describes the fixture configuration.

Choose a build and enter increasing total player counts. The default schedule is `4, 8, 16, 32`. Enter `4, 8, 16, 32, 64` to add the 64-player stage. Each total includes the playable host. Set batch size and join interval to control how quickly new players arrive. Settling time gives the new roster time to run before each measured hold. The server and existing clients stay alive as the roster grows.

Use headless mode to benchmark the KCP simulation and game workload. Enable graphics to exercise the rendered build. Save the rendering setting, workload seed, stage lengths and limits with each result so subsequent runs can be compared under the same conditions.

The report gives the highest connected, sustained and passing counts, with per-stage CPU, private memory, game RTT, attempted and server-accepted inputs, authoritative shots and errors. It also shows the lowest observed Mirror tick rate and the peak of Mirror’s sampled average network update duration when the build reports them. The stage verdict identifies incomplete observation windows. **Download timestamped diagnostics** exports the raw stage samples and recent player logs for a finished run as newline-delimited JSON. The controller uses the same owned Windows process job as soak runs and saves the cleanup outcome separately from the performance verdict.

The initial runner places every player on the dashboard machine. Its reports can identify a configured build limit or a shared-machine admission stop. A gameplay or latency breach on this topology can require a comparison with separate generator capacity before it can be attributed to the server.
