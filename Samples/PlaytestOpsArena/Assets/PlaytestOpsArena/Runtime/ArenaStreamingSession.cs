using System;
using System.IO;
using System.Linq;
using System.Text;
using kcp2k;
using Mirror;
using PlaytestOps.RuntimeStreaming;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;

namespace PlaytestOps.Arena
{
    /// <summary>Opt-in game-owned KCP launch/readiness adapter for the streaming supervisor.</summary>
    public sealed class ArenaStreamingSession : MonoBehaviour
    {
        const string Variable = "PLAYTESTOPS_ARENA_CONFIG";
        [Serializable] sealed class Configuration
        {
            public int protocolVersion, index, playerCount, port;
            public string groupId, sessionId, instanceId, role, address, storagePath;
        }
        [Serializable] sealed class Snapshot
        {
            public string utc, groupId, sessionId, instanceId, role, playerName, scene;
            public int index, playerCount, port, frame, errors, width, height, connections, enabledCameras;
            public double time;
            public bool server, connected, streamingControl, localInputActive;
            public bool hasGameNetworkRtt;
            public double gameNetworkRttMs, gameNetworkRttStdDevMs;
            public long appliedSequence;
            public uint diagnosticId;
            public string[] heldKeys, recentErrors;
            public bool leftHeld, rightHeld, middleHeld;
            public int spaceDown, spaceUp, wasdDown, wasdUp, leftDown, leftUp, rightDown, rightUp;
            public int middleDown, middleUp;
            public ArenaFixtureDriver.PlayerState[] players;
        }
        public static bool Active { get; private set; }
        Configuration config;
        string playerName;
        ArenaRoomManager manager;
        bool launched, markedReady, requestedReady, startRequested;
        float nextWrite;
        readonly Snapshot snapshot = new Snapshot();
        readonly System.Collections.Generic.Queue<string> errors = new System.Collections.Generic.Queue<string>();
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() => Active = false;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Bootstrap()
        {
            if (Application.isEditor) return;
            string json = Environment.GetEnvironmentVariable(Variable);
            if (string.IsNullOrEmpty(json)) return;
            Environment.SetEnvironmentVariable(Variable, null);
            try
            {
                if (json.Length > 8192) throw new InvalidDataException("Oversized arena configuration.");
                var config = JsonUtility.FromJson<Configuration>(json);
                Validate(config);
                Active = true;
                var owner = new GameObject("Arena streaming multiplayer session");
                DontDestroyOnLoad(owner);
                owner.AddComponent<ArenaStreamingSession>().config = config;
            }
            catch (Exception error)
            {
                Debug.LogError("Arena streaming launch configuration rejected: " + error.GetType().Name);
                Application.Quit(3);
            }
        }

        static void Validate(Configuration value)
        {
            if (value == null || value.protocolVersion != 1 || value.playerCount < 2 || value.playerCount > 4 ||
                value.index < 0 || value.index >= value.playerCount || value.port < 1 || value.port > 65535 ||
                value.address != "127.0.0.1" || value.role != (value.index == 0 ? "host" : "client") ||
                !Guid.TryParseExact(value.groupId, "N", out _) || !Guid.TryParseExact(value.sessionId, "N", out _) ||
                !Guid.TryParseExact(value.instanceId, "N", out _) || string.IsNullOrWhiteSpace(value.storagePath) ||
                !Path.IsPathRooted(value.storagePath) || value.storagePath.StartsWith(@"\\", StringComparison.Ordinal))
                throw new InvalidDataException("Invalid arena identity or local KCP parameters.");
            var directory = new DirectoryInfo(Path.GetFullPath(value.storagePath));
            if (directory.Name != value.instanceId || directory.Parent?.Name != value.groupId ||
                !string.Equals(directory.Parent?.Parent?.Name, "Streaming", StringComparison.OrdinalIgnoreCase) ||
                directory.Parent?.Parent?.Parent?.Name != "App_Data")
                throw new InvalidDataException("Arena storage must be the supervisor-owned instance directory.");
            for (var item = directory; item != null; item = item.Parent)
                if (item.Exists && (item.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Linked instance storage is unsupported.");
        }

        void Start()
        {
            Directory.CreateDirectory(config.storagePath);
            playerName = config.index == 0 ? "Host" : "Client " + config.index;
            Application.runInBackground = true;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = 60;
            Application.logMessageReceived += CaptureError;
        }

        void CaptureError(string message, string stack, LogType type)
        {
            if (type != LogType.Error && type != LogType.Assert && type != LogType.Exception) return;
            snapshot.errors++;
            errors.Enqueue(message.Length <= 1200 ? message : message.Substring(0, 1200));
            while (errors.Count > 8) errors.Dequeue();
        }

        void Update()
        {
            manager = manager != null ? manager : NetworkManager.singleton as ArenaRoomManager;
            if (manager == null) return;
            if (!launched)
            {
                launched = true;
                var transport = manager.GetComponent<KcpTransport>();
                if (transport == null) throw new InvalidOperationException("Arena requires KCP.");
                transport.Port = (ushort)config.port;
                bool accepted = config.role == "host" ? manager.Host(playerName) : manager.Join(config.address, playerName);
                if (!accepted) throw new InvalidOperationException("Arena could not start its configured role.");
            }
            var roomPlayer = NetworkClient.localPlayer != null ? NetworkClient.localPlayer.GetComponent<ArenaRoomPlayer>() : null;
            if (!markedReady && manager.IsConnected && manager.IsRoomScene && roomPlayer != null &&
                (config.role != "host" || NetworkServer.active))
            {
                markedReady = true;
                StreamingGameReadiness.MarkReady(config.role);
                Debug.Log("Arena streaming " + playerName + " joined its KCP lobby on port " + config.port + ".");
            }
            if (!requestedReady && roomPlayer != null && manager.IsRoomScene && manager.IsConnected)
                requestedReady = manager.SetLocalReady(true);
            if (!startRequested && config.role == "host" && manager.IsRoomScene &&
                manager.roomSlots.Count == config.playerCount && manager.CanStartGame)
                startRequested = manager.TryStartGame();
            CountInput();
            if (Time.unscaledTime >= nextWrite)
            {
                nextWrite = Time.unscaledTime + .1f;
                WriteSnapshot();
            }
        }

        void CountInput()
        {
            Keyboard keyboard = StreamingInput.Keyboard;
            Mouse mouse = StreamingInput.Mouse;
            if (keyboard != null)
            {
                if (keyboard.spaceKey.wasPressedThisFrame) snapshot.spaceDown++;
                if (keyboard.spaceKey.wasReleasedThisFrame) snapshot.spaceUp++;
                foreach (var key in new[] { keyboard.wKey, keyboard.aKey, keyboard.sKey, keyboard.dKey })
                {
                    if (key.wasPressedThisFrame) snapshot.wasdDown++;
                    if (key.wasReleasedThisFrame) snapshot.wasdUp++;
                }
            }
            if (mouse == null) return;
            if (mouse.leftButton.wasPressedThisFrame) snapshot.leftDown++;
            if (mouse.leftButton.wasReleasedThisFrame) snapshot.leftUp++;
            if (mouse.rightButton.wasPressedThisFrame) snapshot.rightDown++;
            if (mouse.rightButton.wasReleasedThisFrame) snapshot.rightUp++;
            if (mouse.middleButton.wasPressedThisFrame) snapshot.middleDown++;
            if (mouse.middleButton.wasReleasedThisFrame) snapshot.middleUp++;
        }

        void WriteSnapshot()
        {
            var players = FindObjectsByType<ArenaPlayer>();
            var local = players.FirstOrDefault(player => player.isOwned && player.isLocalPlayer);
            snapshot.utc = DateTime.UtcNow.ToString("O");
            snapshot.groupId = config.groupId; snapshot.sessionId = config.sessionId;
            snapshot.instanceId = config.instanceId; snapshot.role = config.role;
            snapshot.index = config.index; snapshot.playerCount = config.playerCount; snapshot.playerName = playerName;
            snapshot.port = config.port; snapshot.frame = Time.frameCount; snapshot.time = Time.unscaledTimeAsDouble;
            snapshot.width = Screen.width; snapshot.height = Screen.height;
            snapshot.scene = SceneManager.GetActiveScene().name;
            snapshot.server = NetworkServer.active; snapshot.connected = NetworkClient.isConnected;
            snapshot.hasGameNetworkRtt = config.role == "client" && NetworkClient.isConnected;
            snapshot.gameNetworkRttMs = snapshot.hasGameNetworkRtt ? NetworkTime.rtt * 1000d : 0d;
            snapshot.gameNetworkRttStdDevMs = snapshot.hasGameNetworkRtt ? Math.Sqrt(NetworkTime.rttVariance) * 1000d : 0d;
            snapshot.connections = NetworkServer.active ? NetworkServer.connections.Count : 0;
            snapshot.enabledCameras = Camera.allCameras.Count(camera => camera.enabled && camera.gameObject.activeInHierarchy);
            snapshot.streamingControl = StreamingInput.HasControl;
            snapshot.localInputActive = local != null && local.LocalInputActive;
            snapshot.appliedSequence = StreamingInput.LastAppliedSequence;
            snapshot.diagnosticId = StreamingInput.LastAppliedDiagnosticId;
            snapshot.heldKeys = StreamingInput.Keyboard == null ? Array.Empty<string>() :
                StreamingInput.Keyboard.allKeys.Where(key => key.isPressed).Select(key => key.name).ToArray();
            snapshot.leftHeld = StreamingInput.Mouse != null && StreamingInput.Mouse.leftButton.isPressed;
            snapshot.rightHeld = StreamingInput.Mouse != null && StreamingInput.Mouse.rightButton.isPressed;
            snapshot.middleHeld = StreamingInput.Mouse != null && StreamingInput.Mouse.middleButton.isPressed;
            snapshot.recentErrors = errors.ToArray();
            snapshot.players = players.Select(player => new ArenaFixtureDriver.PlayerState
            {
                netId = player.netId, name = player.PlayerName, owned = player.isOwned, local = player.isLocalPlayer,
                position = player.transform.position, yaw = player.ViewYaw, pitch = player.ViewPitch,
                health = player.Health, dead = player.IsDead, kills = player.Kills, deaths = player.Deaths,
                shots = player.ShotsFired, hits = player.HitsDealt, damage = player.DamageDealt,
                respawns = player.RespawnCount, tracers = player.TracersObserved,
                acceptedInputs = player.AcceptedInputCount, rejectedInputs = player.RejectedInputCount
            }).ToArray();
            string pending = Path.Combine(config.storagePath, "arena-state.pending");
            string target = Path.Combine(config.storagePath, "arena-state.json");
            try
            {
                string json = JsonUtility.ToJson(snapshot, true);
                File.WriteAllText(pending, json, Utf8);
                if (File.Exists(target)) File.Replace(pending, target, null);
                else File.Move(pending, target);
            }
            catch (IOException) { /* A reader may briefly hold the previous observation. */ }
        }

        void OnDestroy() => Application.logMessageReceived -= CaptureError;
    }
}
