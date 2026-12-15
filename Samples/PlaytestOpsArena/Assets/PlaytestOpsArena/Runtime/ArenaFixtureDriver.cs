using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Mirror;
using kcp2k;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.SceneManagement;

namespace PlaytestOps.Arena
{
    /// <summary>
    /// Optional native launch roles and file-based local acceptance driver.
    /// The test interface is absent unless explicitly launched with --arena-test-dir.
    /// It drives the same room APIs and owner input path; it never injects OS input.
    /// </summary>
    public sealed class ArenaFixtureDriver : MonoBehaviour
    {
        [Serializable] public sealed class Command
        {
            public int id;
            public string action;
            public string name;
            public string address;
            public float moveX, moveY, lookX, lookY;
            public bool fire, ready;
        }
        [Serializable] public sealed class PlayerState
        {
            public uint netId;
            public string name;
            public bool owned, local, dead;
            public Vector3 position;
            public float yaw, pitch;
            public int health, kills, deaths, shots, hits, damage, respawns, tracers, acceptedInputs, rejectedInputs;
        }
        [Serializable] public sealed class RoomState
        {
            public uint netId;
            public string name;
            public bool owned, ready;
        }
        [Serializable] public sealed class State
        {
            public string utc, scene, role, lastAction, lastResult;
            public int frame, commandId, connections, enabledCameras, errors, liveTracers;
            public bool server, connected, connecting;
            public bool focused, keyboardEnabled, keyboardW, localInputActive, usingTestInput;
            public string keyboardName;
            public double time;
            public RoomState[] room;
            public PlayerState[] players;
            public string[] recentErrors;
        }

        static ArenaFixtureDriver instance;
        string directory, role;
        bool launched;
        float nextPoll;
        int lastId, errors;
        string lastAction = "", lastResult = "";
        readonly Queue<string> recentErrors = new Queue<string>();
        Keyboard acceptanceKeyboard;
        Mouse acceptanceMouse;
        bool holdingKeys, heldFire;
        Vector2 heldMove;
        InputSettings.BackgroundBehavior originalBackgroundBehavior;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() { instance = null; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Launch()
        {
            if (instance != null) return;
            if (Argument("--arena-role") == null && Argument("--arena-test-dir") == null) return;
            instance = new GameObject("Arena optional launch / acceptance driver").AddComponent<ArenaFixtureDriver>();
            DontDestroyOnLoad(instance.gameObject);
        }

        public static string Argument(string key)
        {
            var args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++) if (args[i] == key) return args[i + 1];
            return null;
        }

        void Awake()
        {
            Application.runInBackground = true;
            role = Argument("--arena-role") ?? "manual";
            directory = Argument("--arena-test-dir");
            if (directory != null)
            {
                Directory.CreateDirectory(directory);
                // Synthetic input belongs to this opted-in test process, including when another
                // native client's window has focus. Physical input remains focus-gated in ArenaPlayer.
                originalBackgroundBehavior = InputSystem.settings.backgroundBehavior;
                InputSystem.settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
            }
            Application.logMessageReceived += CaptureLog;
        }

        void OnDestroy()
        {
            Application.logMessageReceived -= CaptureLog;
            if (acceptanceKeyboard != null) InputSystem.RemoveDevice(acceptanceKeyboard);
            if (acceptanceMouse != null) InputSystem.RemoveDevice(acceptanceMouse);
            if (directory != null) InputSystem.settings.backgroundBehavior = originalBackgroundBehavior;
        }

        void CaptureLog(string message, string stack, LogType type)
        {
            if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert) return;
            errors++;
            recentErrors.Enqueue(message.Length > 1200 ? message.Substring(0, 1200) : message);
            while (recentErrors.Count > 8) recentErrors.Dequeue();
        }

        void Update()
        {
            if (holdingKeys) QueueKeys();
            if (Time.unscaledTime < nextPoll) return;
            nextPoll = Time.unscaledTime + .1f;
            var manager = NetworkManager.singleton as ArenaRoomManager;
            if (manager != null && !launched)
            {
                launched = true;
                if (ushort.TryParse(Argument("--arena-port"), out ushort port)) manager.GetComponent<KcpTransport>().Port = port;
                string name = Argument("--arena-name") ?? (role == "host" ? "Host" : "Client");
                if (role == "host") manager.Host(name);
                else if (role == "client") manager.Join(Argument("--arena-address") ?? "localhost", name);
            }
            if (directory == null) return;
            try
            {
                string path = Path.Combine(directory, "command.json");
                if (File.Exists(path) && new FileInfo(path).Length <= 4096)
                {
                    var command = JsonUtility.FromJson<Command>(File.ReadAllText(path));
                    if (command != null && command.id > lastId)
                    {
                        lastId = command.id;
                        lastAction = command.action;
                        Execute(manager, command);
                    }
                }
                var snapshot = Snapshot(manager);
                string temp = Path.Combine(directory, "state.tmp");
                File.WriteAllText(temp, JsonUtility.ToJson(snapshot, true));
                File.Copy(temp, Path.Combine(directory, "state.json"), true);
            }
            catch (IOException) { /* Another local process may be finishing an atomic command write. */ }
            catch (Exception e) { lastResult = e.GetType().Name + ": " + e.Message; }
        }

        void Execute(ArenaRoomManager manager, Command cmd)
        {
            if (manager == null) { lastResult = "manager unavailable"; return; }
            var local = NetworkClient.localPlayer != null ? NetworkClient.localPlayer.GetComponent<ArenaPlayer>() : null;
            switch (cmd.action)
            {
                case "host": manager.Host(cmd.name ?? "Host"); break;
                case "join": manager.Join(cmd.address ?? "localhost", cmd.name ?? "Client"); break;
                case "ready": manager.SetLocalReady(cmd.ready); break;
                case "start":
                    object result = typeof(ArenaRoomManager).GetMethod("TryStartGame").Invoke(manager, null);
                    lastResult = result == null ? "requested" : result.ToString(); return;
                case "leave": manager.Leave(); break;
                case "input":
                    ReleaseKeys();
                    lastResult = local != null && local.SetTestInput(new Vector2(cmd.moveX, cmd.moveY), new Vector2(cmd.lookX, cmd.lookY), cmd.fire) ? "accepted" : "no owned player / test input refused";
                    return;
                case "keys":
                    if (local == null) { lastResult = "no owned player"; return; }
                    local.ClearTestInput();
                    if (acceptanceKeyboard == null) acceptanceKeyboard = InputSystem.AddDevice<Keyboard>("Arena acceptance keyboard");
                    if (acceptanceMouse == null) acceptanceMouse = InputSystem.AddDevice<Mouse>("Arena acceptance mouse");
                    heldMove = new Vector2(cmd.moveX, cmd.moveY); heldFire = cmd.fire; holdingKeys = true;
                    QueueKeys(); lastResult = "Unity keyboard/mouse state queued"; return;
                case "release": ReleaseKeys(); if (local != null) local.ClearTestInput(); break;
                case "capture": ScreenCapture.CaptureScreenshot(Path.Combine(directory, "capture-" + cmd.id + ".png")); break;
                case "quit": Application.Quit(); break;
                default: lastResult = "unknown action"; return;
            }
            lastResult = "requested";
        }

        void QueueKeys()
        {
            if (!acceptanceKeyboard.enabled) InputSystem.EnableDevice(acceptanceKeyboard);
            if (!acceptanceMouse.enabled) InputSystem.EnableDevice(acceptanceMouse);
            acceptanceKeyboard.MakeCurrent();
            acceptanceMouse.MakeCurrent();
            var keys = new List<Key>();
            if (heldMove.x > .5f) keys.Add(Key.D);
            if (heldMove.x < -.5f) keys.Add(Key.A);
            if (heldMove.y > .5f) keys.Add(Key.W);
            if (heldMove.y < -.5f) keys.Add(Key.S);
            InputSystem.QueueStateEvent(acceptanceKeyboard, new KeyboardState(keys.ToArray()));
            InputSystem.QueueStateEvent(acceptanceMouse, new MouseState { buttons = (ushort)(heldFire ? 1 : 0) });
        }

        void ReleaseKeys()
        {
            holdingKeys = false;
            heldMove = Vector2.zero; heldFire = false;
            if (acceptanceKeyboard != null) InputSystem.QueueStateEvent(acceptanceKeyboard, new KeyboardState());
            if (acceptanceMouse != null) InputSystem.QueueStateEvent(acceptanceMouse, new MouseState());
        }

        State Snapshot(ArenaRoomManager manager)
        {
            var players = FindObjectsByType<ArenaPlayer>();
            var local = players.FirstOrDefault(p => p.isLocalPlayer && p.isOwned);
            return new State
            {
                utc = DateTime.UtcNow.ToString("O"), scene = SceneManager.GetActiveScene().name,
                role = role, frame = Time.frameCount, time = Time.unscaledTimeAsDouble,
                commandId = lastId, lastAction = lastAction, lastResult = lastResult,
                server = NetworkServer.active, connected = NetworkClient.isConnected, connecting = NetworkClient.isConnecting,
                focused = Application.isFocused, keyboardEnabled = Keyboard.current != null && Keyboard.current.enabled,
                keyboardW = Keyboard.current != null && Keyboard.current.wKey.isPressed,
                keyboardName = Keyboard.current != null ? Keyboard.current.name : "none",
                localInputActive = local != null && local.LocalInputActive,
                usingTestInput = local != null && local.UsingTestInput,
                connections = NetworkServer.active ? NetworkServer.connections.Count : 0,
                enabledCameras = Camera.allCameras.Count(c => c.enabled && c.gameObject.activeInHierarchy),
                errors = errors, recentErrors = recentErrors.ToArray(),
                liveTracers = FindObjectsByType<LineRenderer>().Count(l => l.enabled),
                room = manager == null ? Array.Empty<RoomState>() : manager.roomSlots.Where(p => p != null).Select(p => new RoomState
                {
                    netId = p.netId, name = ReadName(p), owned = p.isOwned, ready = p.readyToBegin
                }).ToArray(),
                players = players.Select(p => new PlayerState
                {
                    netId = p.netId, name = ReadName(p), owned = p.isOwned, local = p.isLocalPlayer,
                    position = p.transform.position, yaw = p.transform.eulerAngles.y,
                    pitch = p.viewPivot != null ? p.viewPivot.localEulerAngles.x : 0,
                    health = p.Health, dead = p.IsDead, kills = p.Kills, deaths = p.Deaths,
                    shots = p.ShotsFired, hits = p.HitsDealt, damage = p.DamageDealt,
                    respawns = p.RespawnCount, tracers = p.TracersObserved,
                    acceptedInputs = p.AcceptedInputCount, rejectedInputs = p.RejectedInputCount
                }).ToArray()
            };
        }

        static string ReadName(Component component)
        {
            foreach (string name in new[] { "PlayerName", "DisplayName", "playerName", "displayName" })
            {
                var property = component.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
                if (property != null) return property.GetValue(component)?.ToString() ?? "";
                var field = component.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public);
                if (field != null) return field.GetValue(component)?.ToString() ?? "";
            }
            return component.name;
        }
    }
}
