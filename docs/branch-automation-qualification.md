# Branch automation qualification

On November 29, 2026, PlaytestOps watched a local UVCS repository containing a copy of PlaytestOps Test. Both rules were saved through the **Automations** dashboard before the first test check-in. Unity 6000.6.0f1 ran on Windows. The build used the game's Mirror/KCP arena, and the dashboard recorded each workload against its input build.

## Release candidate

| Gate | Observed outcome |
| --- | --- |
| Main Edit Mode | The player prefab had a `NetworkIdentity` and a standing `CharacterController` with the expected capsule dimensions. One selected NUnit test passed. |
| Main Play Mode | The running game loaded the arena and found distinct spawn slots and positions for at least two players. One selected NUnit test passed. |
| Main → Staging | UVCS recorded the merge of Main changeset 11 into Staging as changeset 12. |
| Windows build | The isolated batch build produced `e704c3d55cdff8695583cecbaa14bc36` with zero errors and 21 warnings. Its manifest matched the Staging revision. Independent verification checked all 216 listed artifact sizes and all 11 recorded SHA-256 hashes. |
| Load | Four players stayed active for 30.02 seconds, then eight stayed active for 30.02 seconds. Both stages reported zero game errors. The server accepted 112 and 226 inputs per second respectively. All player processes were released. |
| Soak | Two players stayed connected for 600.01 measured seconds. The host completed 413 activity cycles and the client completed 416. Both recorded zero errors and zero disconnects. PlaytestOps released both processes. |
| Staging → Prod | After the soak passed, UVCS recorded the merge of Staging changeset 12 into Prod as changeset 13. The three revisions had matching file trees. |

The local qualification dashboard retains Main run `6faaef36efd44f759e5ad96193029e25`, Staging run `64f7b6f6877942a898c6bb1e6682a3f5`, load report `3a5e431aeb544ea3aeaad83268bca69a`, and soak report `1fd2b827844f4275b0161b04080caa97`. The release verifier checked the NUnit XML, artifact manifest, both workload reports, and native UVCS merge links for changesets 11, 12, and 13. [Qualification ticket and demo](https://awsomeleodai.atlassian.net/browse/LDAI-48)

## Failed candidate

Main changeset 4 set the player capsule height to 1.1 m. Unity's Edit Mode test rejected it against its 1.6–2.1 m range. PlaytestOps skipped Play Mode and promotion. Native UVCS showed both Staging and Prod still at changeset 1. The dashboard retained the failing NUnit XML under run `f41587f220c54066a5fb8e5e39d346bb`.

The live run also exposed two release issues. UVCS can report a new file revision after a file is changed and restored to identical bytes. PlaytestOps now compares its contents and permissions before deciding it is safe to promote. Unity's Windows build also rewrote tracked URP settings. Running the batch build in a disposable project copy kept the qualified source intact for the subsequent multiplayer gates.
