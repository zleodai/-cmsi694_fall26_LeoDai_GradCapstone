using System;
using System.Collections;
using System.IO;
using System.Net;
using System.Text;
using Mirror;
using PlaytestOps.Arena;
using PlaytestOps.RuntimeStreaming;
using UnityEngine;
using KcpTransport = kcp2k.KcpTransport;

namespace PlaytestOps.Samples.Load {
    /// <summary>Starts one opted-in arena participant and reports its owned player activity.</summary>
    public sealed class ArenaLoadDriver : MonoBehaviour {
        [Serializable]
        private sealed class Configuration {
            public string groupId = "", sessionId = "", instanceId = "", role = "", address = "", storagePath = "";
            public int protocolVersion = 0, index = 0, playerCount = 0, initialPlayerCount = 0, port = 0, seed = 0;
        }

        [Serializable]
        private sealed class Observation {
            public string groupId, sessionId, instanceId, utc, rttUtc, lastError, lastDisconnect;
            public int playerCount, cycles, attemptedInputs, acceptedInputs, shots, errors, disconnects, droppedEvents;
            public int serverTickRate;
            public uint checkpointHash;
            public double rttMs, serverNetworkUpdateMs;
            public bool ready, connected, hasRtt;
        }

        private const string Launch_Variable = "PLAYTESTOPS_LOAD_CONFIG";
        private const int Phase_Ticks = 18;
        private const int Cycle_Ticks = Phase_Ticks * 4;
        private static readonly UTF8Encoding Utf8 = new(false);
        private readonly Observation observation = new();
        private Configuration configuration;
        private ArenaLoadNetworkManager manager;
        private ArenaPlayer ownedPlayer;
        private string startPath, snapshotPath, temporaryPath;
        private bool activityStarted, readinessPublished, disconnectObserved;
        private double nextSnapshot, lastPongTime = double.NegativeInfinity;
        private int tick;
        private uint randomState;
        private Vector2 movement, look;

        private bool IsHost => configuration.index == 0;

        private void OnDestroy() {
            NetworkDiagnostics.InMessageEvent -= OnNetworkMessage;
            if (ownedPlayer != null) ownedPlayer.ClearTestInput();
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void InitializeFromLaunch() {
            if (Application.isEditor) return;
            string json = Environment.GetEnvironmentVariable(Launch_Variable);
            if (string.IsNullOrEmpty(json)) return;
            Environment.SetEnvironmentVariable(Launch_Variable, null);
            try {
                if (json.Length > 8192) throw new InvalidDataException("Oversized arena load configuration.");
                var configuration = JsonUtility.FromJson<Configuration>(json);
                Validate(configuration);
                var driverObject = new GameObject("PlaytestOps arena load participant");
                DontDestroyOnLoad(driverObject);
                driverObject.AddComponent<ArenaLoadDriver>().Initialize(configuration);
            } catch (Exception error) {
                Debug.LogError($"[PlaytestOps] Arena load launch configuration rejected: {error.GetType().Name}.");
                Application.Quit(3);
            }
        }

        private void Initialize(Configuration value) {
            configuration = value;
            startPath = Path.Combine(value.storagePath, "soak-start");
            snapshotPath = Path.Combine(value.storagePath, "soak-state.json");
            temporaryPath = Path.Combine(value.storagePath, "soak-state.pending");
            observation.groupId = value.groupId;
            observation.sessionId = value.sessionId;
            observation.instanceId = value.instanceId;
            observation.checkpointHash = 2166136261u;
            randomState = unchecked((uint)value.seed ^ (0x9e3779b9u * (uint)(1 + value.index)));
        }

        private IEnumerator Start() {
            if (NetworkManager.singleton is not ArenaRoomManager roomManager ||
                roomManager.transport is not KcpTransport transport || transport.gameObject != roomManager.gameObject ||
                roomManager.playerPrefab == null ||
                !roomManager.playerPrefab.TryGetComponent<ArenaPlayer>(out _) ||
                !roomManager.playerPrefab.TryGetComponent<CharacterController>(out _)) {
                Debug.LogError("[PlaytestOps] Arena load requires the PlaytestOps Test KCP lobby and gameplay prefab.");
                Application.Quit(3);
                yield break;
            }

            Application.runInBackground = true;
            QualitySettings.vSyncCount = 0;
            // Mirror sets the server frame rate from its tick rate. Use a bounded rate for client workers.
            Application.targetFrameRate = 60;
            var networkObject = roomManager.gameObject;
            var playerPrefab = roomManager.playerPrefab;
            var gameplayScene = roomManager.GameplayScene;
            var lobbyScene = roomManager.RoomScene;
            int sendRate = roomManager.sendRate;
            if (networkObject.TryGetComponent<ArenaLobbyUI>(out var lobbyUI)) lobbyUI.enabled = false;
            roomManager.enabled = false;
            Destroy(roomManager);
            // Mirror prevents a second persistent manager while the old singleton still exists.
            yield return null;

            networkObject.SetActive(false);
            manager = networkObject.AddComponent<ArenaLoadNetworkManager>();
            manager.transport = transport;
            manager.playerPrefab = playerPrefab;
            manager.offlineScene = lobbyScene;
            manager.onlineScene = gameplayScene;
            manager.maxConnections = configuration.playerCount;
            manager.sendRate = sendRate;
            manager.networkAddress = configuration.address;
            manager.dontDestroyOnLoad = true;
            manager.autoCreatePlayer = true;
            transport.Port = (ushort)configuration.port;
            networkObject.SetActive(true);

            try {
                if (IsHost) manager.StartHost();
                else {
                    NetworkDiagnostics.InMessageEvent += OnNetworkMessage;
                    manager.StartClient();
                }
            } catch (Exception error) {
                Debug.LogError($"[PlaytestOps] Arena load could not start {configuration.role}: {error.Message}");
                Application.Quit(3);
            }
        }

        private void OnNetworkMessage(NetworkDiagnostics.MessageInfo message) {
            if (message.message is not NetworkPongMessage) return;
            lastPongTime = Time.realtimeSinceStartupAsDouble;
            observation.rttUtc = DateTime.UtcNow.ToString("O");
        }

        private void FixedUpdate() {
            if (!activityStarted || ownedPlayer == null || !ownedPlayer.LocalInputActive) return;
            if (tick == 0) {
                randomState = unchecked(randomState * 1664525u + 1013904223u);
                movement = (randomState & 1) == 0 ? Vector2.up : Vector2.right;
                look = new Vector2((randomState & 0x80000000u) == 0 ? 75 : -75, 0);
            }

            int phase = tick / Phase_Ticks;
            if (!ownedPlayer.SetTestInput(phase == 0 ? movement : Vector2.zero,
                phase == 1 ? look : Vector2.zero, phase == 2)) return;
            if (++tick < Cycle_Ticks) return;
            tick = 0;
            observation.cycles++;
            observation.checkpointHash = unchecked((observation.checkpointHash ^ randomState) * 16777619u);
        }

        private void Update() {
            if (manager == null) return;
            double now = Time.realtimeSinceStartupAsDouble;
            if (now < nextSnapshot) return;
            nextSnapshot = now + 0.5;

            var identity = NetworkClient.localPlayer;
            var player = identity == null ? null : identity.GetComponent<ArenaPlayer>();
            if (ownedPlayer != player) {
                if (ownedPlayer != null) ownedPlayer.ClearTestInput();
                ownedPlayer = player;
            }

            observation.connected = NetworkClient.isConnected;
            observation.ready = observation.connected && NetworkClient.ready && Utils.IsSceneActive(manager.onlineScene) &&
                ownedPlayer != null && ownedPlayer.isLocalPlayer && ownedPlayer.TestInputAllowed &&
                (!IsHost || NetworkServer.active);
            if (observation.ready && !readinessPublished) {
                readinessPublished = true;
                StreamingGameReadiness.MarkReady(configuration.role);
                Debug.Log($"[PlaytestOps] Arena load {configuration.role} slot {configuration.index} has an owned gameplay avatar.");
            }
            if (observation.ready && !activityStarted) activityStarted = File.Exists(startPath);
            if (ownedPlayer != null) {
                observation.attemptedInputs = ownedPlayer.InputSamplesSent;
                observation.acceptedInputs = ownedPlayer.AcceptedInputCount;
                observation.shots = ownedPlayer.ShotsFired;
            }
            if (IsHost) {
                observation.playerCount = manager.ReadyPlayers;
                observation.serverTickRate = NetworkServer.actualTickRate;
                observation.serverNetworkUpdateMs = NetworkServer.fullUpdateDuration.average * 1000;
                observation.disconnects = manager.DisconnectCount;
                observation.lastDisconnect = manager.LastDisconnect;
            } else if (readinessPublished && !observation.connected && !disconnectObserved) {
                disconnectObserved = true;
                observation.disconnects++;
                observation.lastDisconnect = $"Client {configuration.index}";
            }

            observation.hasRtt = observation.connected && !IsHost && now - lastPongTime <= 3;
            observation.rttMs = observation.hasRtt ? NetworkTime.rtt * 1000d : 0d;
            SoakDiagnostics.ReadErrors(out observation.errors, out observation.droppedEvents, out observation.lastError);
            WriteSnapshot();
        }

        private static void Validate(Configuration value) {
            if (value == null || value.protocolVersion != 1 ||
                value.playerCount < 2 || value.playerCount > ArenaLoadNetworkManager.Maximum_Fixture_Players ||
                value.initialPlayerCount < 2 || value.initialPlayerCount > value.playerCount ||
                value.index < 0 || value.index >= value.playerCount ||
                value.role != (value.index == 0 ? "host" : "client") ||
                value.port < 1 || value.port > ushort.MaxValue ||
                !IPAddress.TryParse(value.address, out var address) || !IPAddress.IsLoopback(address) ||
                !Guid.TryParseExact(value.groupId, "N", out _) ||
                !Guid.TryParseExact(value.sessionId, "N", out _) ||
                !Guid.TryParseExact(value.instanceId, "N", out _) ||
                string.IsNullOrEmpty(value.storagePath) || !Path.IsPathFullyQualified(value.storagePath) ||
                value.storagePath.StartsWith(@"\\", StringComparison.Ordinal))
                throw new InvalidDataException("Invalid arena load identity, schedule, or KCP parameters.");

            var directory = new DirectoryInfo(Path.GetFullPath(value.storagePath));
            if (!directory.Exists || directory.Name != value.instanceId || directory.Parent?.Name != value.groupId ||
                directory.Parent?.Parent?.Name != "Streaming" || directory.Parent?.Parent?.Parent?.Name != "App_Data")
                throw new InvalidDataException("Expected the supervisor-owned arena load instance directory.");
            for (; directory != null; directory = directory.Parent) {
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Linked instance storage is unsupported.");
            }
        }

        private void WriteSnapshot() {
            observation.utc = DateTime.UtcNow.ToString("O");
            try {
                File.WriteAllText(temporaryPath, JsonUtility.ToJson(observation), Utf8);
                if (File.Exists(snapshotPath)) File.Replace(temporaryPath, snapshotPath, null);
                else File.Move(temporaryPath, snapshotPath);
            } catch (IOException) {
                // Keep the last complete sample when a reader briefly shares the file.
            }
        }
    }
}
