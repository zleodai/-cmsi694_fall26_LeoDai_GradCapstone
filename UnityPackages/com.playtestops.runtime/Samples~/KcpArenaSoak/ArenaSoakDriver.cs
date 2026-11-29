using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Mirror;
using PlaytestOps.Arena;
using PlaytestOps.RuntimeStreaming;
using UnityEngine;

namespace PlaytestOps.Samples.Soak
{
    /// <summary>Opt-in workload for the KCP arena's ordinary, server-authoritative player.</summary>
    public sealed class ArenaSoakDriver : MonoBehaviour
    {
        [Serializable]
        sealed class Configuration
        {
            public string groupId, sessionId, instanceId, storagePath;
            public int protocolVersion, index, playerCount, seed;
            public bool soak;
        }

        [Serializable]
        sealed class Observation
        {
            public string groupId, sessionId, instanceId, utc, rttUtc, lastError, lastDisconnect;
            public int cycles, acceptedInputs, shots, errors, disconnects, droppedEvents;
            public uint checkpointHash;
            public double rttMs;
            public bool ready, connected, hasRtt;
        }

        const int PhaseTicks = 18;
        const int CycleTicks = PhaseTicks * 4;
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        readonly Observation observation = new Observation();
        readonly Dictionary<int, string> namesByConnection = new Dictionary<int, string>();
        Configuration config;
        ArenaPlayer localPlayer;
        bool activityStarted, observingDisconnects;
        double nextSnapshot, lastPongTime = double.NegativeInfinity;
        string barrierPath, snapshotPath, temporaryPath;
        int tick;
        uint randomState;
        Vector2 move, look;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Bootstrap()
        {
            if (Application.isEditor) return;
            // The existing arena bootstrap consumes the configuration after the first scene loads.
            var json = Environment.GetEnvironmentVariable("PLAYTESTOPS_ARENA_CONFIG");
            if (string.IsNullOrEmpty(json) || json.Length > 8192) return;
            var config = JsonUtility.FromJson<Configuration>(json);
            if (config == null || !config.soak) return;
            if (!ValidDirectory(config)) throw new InvalidDataException("Invalid PlaytestOps soak instance configuration.");
            var owner = new GameObject("PlaytestOps arena soak");
            DontDestroyOnLoad(owner);
            owner.AddComponent<ArenaSoakDriver>().Initialize(config);
        }

        static bool ValidDirectory(Configuration value)
        {
            if (value.protocolVersion != 1 || value.playerCount < 2 || value.playerCount > 4 ||
                value.index < 0 || value.index >= value.playerCount ||
                !Guid.TryParseExact(value.groupId, "N", out _) || !Guid.TryParseExact(value.sessionId, "N", out _) ||
                !Guid.TryParseExact(value.instanceId, "N", out _) || string.IsNullOrWhiteSpace(value.storagePath) ||
                !Path.IsPathRooted(value.storagePath) || value.storagePath.StartsWith(@"\\", StringComparison.Ordinal)) return false;
            var dir = new DirectoryInfo(Path.GetFullPath(value.storagePath));
            if (!dir.Exists || dir.Name != value.instanceId || dir.Parent?.Name != value.groupId ||
                dir.Parent.Parent?.Name != "Streaming" || dir.Parent.Parent.Parent?.Name != "App_Data") return false;
            for (; dir != null; dir = dir.Parent)
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }

        void Initialize(Configuration value)
        {
            config = value;
            barrierPath = Path.Combine(value.storagePath, "soak-start");
            snapshotPath = Path.Combine(value.storagePath, "soak-state.json");
            temporaryPath = Path.Combine(value.storagePath, "soak-state.pending");
            observation.groupId = value.groupId;
            observation.sessionId = value.sessionId;
            observation.instanceId = value.instanceId;
            observation.checkpointHash = 2166136261u;
            randomState = unchecked((uint)value.seed ^ (0x9e3779b9u * (uint)(1 + value.index)));
        }

        void Start()
        {
            if (config.index > 0) NetworkDiagnostics.InMessageEvent += OnNetworkMessage;
        }

        void OnNetworkMessage(NetworkDiagnostics.MessageInfo message)
        {
            if (!(message.message is NetworkPongMessage)) return;
            lastPongTime = Time.realtimeSinceStartupAsDouble;
            observation.rttUtc = DateTime.UtcNow.ToString("O");
        }

        void FixedUpdate()
        {
            if (!activityStarted || localPlayer == null || !localPlayer.LocalInputActive) return;
            if (tick == 0)
            {
                // Fixed-width arithmetic keeps the same command sequence across players, runtimes and replays.
                randomState = unchecked(randomState * 1664525u + 1013904223u);
                move = (randomState & 1) == 0 ? Vector2.up : Vector2.right;
                look = new Vector2((randomState & 0x80000000u) == 0 ? 75 : -75, 0);
            }
            int phase = tick / PhaseTicks;
            if (!localPlayer.SetTestInput(phase == 0 ? move : Vector2.zero,
                phase == 1 ? look : Vector2.zero, phase == 2)) return;
            if (++tick < CycleTicks) return;
            tick = 0;
            observation.cycles++;
            observation.checkpointHash = unchecked((observation.checkpointHash ^ randomState) * 16777619u);
        }

        void Update()
        {
            double now = Time.realtimeSinceStartupAsDouble;
            if (now < nextSnapshot) return;
            nextSnapshot = now + 0.5;
            var identity = NetworkClient.localPlayer;
            var player = identity != null ? identity.GetComponent<ArenaPlayer>() : null;
            if (localPlayer != player)
            {
                if (localPlayer != null) localPlayer.ClearTestInput();
                localPlayer = player;
            }
            observation.connected = NetworkClient.isConnected;
            var manager = NetworkManager.singleton as ArenaRoomManager;
            observation.ready = observation.connected && manager != null && manager.IsGameplayScene &&
                localPlayer != null && localPlayer.isLocalPlayer && localPlayer.TestInputAllowed &&
                HasExpectedPlayers();
            if (observation.ready && !observingDisconnects)
            {
                // Mirror installs these callbacks while starting the transport.
                if (config.index == 0) NetworkServer.OnDisconnectedEvent += OnServerDisconnect;
                else NetworkClient.OnDisconnectedEvent += OnClientDisconnect;
                observingDisconnects = true;
            }
            if (observation.ready && !activityStarted) activityStarted = File.Exists(barrierPath);
            if (localPlayer != null)
            {
                // Both counters are SyncVars incremented on the server, including for the host player.
                observation.acceptedInputs = localPlayer.AcceptedInputCount;
                observation.shots = localPlayer.ShotsFired;
            }
            observation.hasRtt = observation.connected && config.index > 0 && now - lastPongTime <= 3;
            observation.rttMs = observation.hasRtt ? NetworkTime.rtt * 1000d : 0d;
            SoakDiagnostics.ReadErrors(out observation.errors, out observation.droppedEvents, out observation.lastError);
            WriteSnapshot();
        }

        bool HasExpectedPlayers()
        {
            int players = 0;
            foreach (var entry in NetworkClient.spawned.Values)
            {
                if (entry == null || !entry.TryGetComponent<ArenaPlayer>(out var arenaPlayer)) continue;
                players++;
                if (config.index == 0 && entry.connectionToClient != null)
                    namesByConnection[entry.connectionToClient.connectionId] = arenaPlayer.PlayerName;
            }
            return players == config.playerCount && (config.index != 0 || NetworkServer.connections.Count == players);
        }

        void OnClientDisconnect() => RecordDisconnect("Client " + config.index);

        void OnServerDisconnect(NetworkConnectionToClient connection)
        {
            RecordDisconnect(namesByConnection.TryGetValue(connection.connectionId, out var name)
                ? name : "Connection " + connection.connectionId);
        }

        void RecordDisconnect(string player)
        {
            observation.disconnects++;
            observation.lastDisconnect = player;
            observation.ready = false;
            WriteSnapshot();
        }

        void WriteSnapshot()
        {
            observation.utc = DateTime.UtcNow.ToString("O");
            try
            {
                File.WriteAllText(temporaryPath, JsonUtility.ToJson(observation), Utf8);
                if (File.Exists(snapshotPath)) File.Replace(temporaryPath, snapshotPath, null);
                else File.Move(temporaryPath, snapshotPath);
            }
            catch (IOException) { /* Readers use the previous complete observation until the next sample. */ }
        }

        void OnDestroy()
        {
            NetworkDiagnostics.InMessageEvent -= OnNetworkMessage;
            NetworkServer.OnDisconnectedEvent -= OnServerDisconnect;
            NetworkClient.OnDisconnectedEvent -= OnClientDisconnect;
            if (localPlayer != null) localPlayer.ClearTestInput();
        }
    }
}
