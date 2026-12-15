using System;
using Mirror;
using UnityEngine;

namespace PlaytestOps.Arena
{
    /// <summary>
    /// KCP-friendly room manager for the local FPS fixture. The host explicitly starts
    /// the game after the ready barrier; Mirror keeps ownership of room slots and scene swaps.
    /// </summary>
    public sealed class ArenaRoomManager : NetworkRoomManager
    {
        private const int MinimumArenaPlayers = 2;
        private string requestedPlayerName = "Player";
        private bool sessionAttempted;
        private bool hasConnected;
        private bool leaveRequested;

        public event Action StateChanged;

        public string StatusMessage { get; private set; } = "Ready";
        public string ErrorMessage { get; private set; } = string.Empty;
        public string LocalPlayerName => requestedPlayerName;
        public bool HasSession => NetworkClient.active || NetworkServer.active;
        public bool IsConnected => NetworkClient.active && NetworkClient.isConnected;
        public bool IsHost => NetworkServer.active && NetworkClient.active;
        public bool IsRoomScene => Utils.IsSceneActive(RoomScene);
        public bool IsGameplayScene => Utils.IsSceneActive(GameplayScene);

        public bool CanStartGame
        {
            get
            {
                if (!IsHost || !IsRoomScene || !NetworkServer.active
                    || NetworkServer.isLoadingScene || NetworkClient.isLoadingScene)
                    return false;

                CountReadyPlayers(out int players, out int ready, out bool completeRoster);
                int requiredPlayers = Mathf.Max(MinimumArenaPlayers, minPlayers);
                return completeRoster && players >= requiredPlayers && ready == players;
            }
        }

        public override void Awake()
        {
            // The manager and its UI must survive the RoomScene/GameplayScene transition.
            dontDestroyOnLoad = true;
            autoCreatePlayer = true;
            showRoomGUI = false;
            base.Awake();
        }

        /// <summary>Start a local KCP host using the transport configured by the scene builder.</summary>
        public bool Host(string displayName)
        {
            if (!CanStartSession(out string error))
                return Fail(error);

            SetRequestedPlayerName(displayName);
            networkAddress = "localhost";
            sessionAttempted = true;
            hasConnected = false;
            leaveRequested = false;
            ClearError();
            SetStatus("Starting host…");

            try
            {
                StartHost();
                return true;
            }
            catch (Exception exception)
            {
                sessionAttempted = false;
                return Fail("Host could not start: " + exception.Message);
            }
        }

        /// <summary>Join a host by address. The scene builder configures the KCP port.</summary>
        public bool Join(string address, string displayName)
        {
            if (!CanStartSession(out string error))
                return Fail(error);

            string target = (address ?? string.Empty).Trim();
            if (target.Length == 0)
                return Fail("Enter the host address first.");

            SetRequestedPlayerName(displayName);
            networkAddress = target;
            sessionAttempted = true;
            hasConnected = false;
            leaveRequested = false;
            ClearError();
            SetStatus("Connecting to " + target + "…");

            try
            {
                StartClient();
                return true;
            }
            catch (Exception exception)
            {
                sessionAttempted = false;
                return Fail("Connection could not start: " + exception.Message);
            }
        }

        /// <summary>Send the local room player's ready state to the server.</summary>
        public bool SetLocalReady(bool ready)
        {
            if (!IsConnected || !IsRoomScene || NetworkClient.localPlayer == null)
                return Fail("The local player is not in the lobby yet.");

            ArenaRoomPlayer localPlayer = NetworkClient.localPlayer.GetComponent<ArenaRoomPlayer>();
            if (localPlayer == null || !localPlayer.isLocalPlayer)
                return Fail("The local room player is not available.");

            ClearError();
            localPlayer.CmdChangeReadyState(ready);
            SetStatus(ready ? "Marked ready." : "Ready state cleared.");
            return true;
        }

        /// <summary>Start only from the host after at least two players are all ready.</summary>
        public bool TryStartGame()
        {
            if (!IsHost)
                return Fail("Only the host can start the game.");

            if (NetworkServer.isLoadingScene || NetworkClient.isLoadingScene)
                return Fail("Wait for the current scene change to finish.");

            if (!CanStartGame)
            {
                CountReadyPlayers(out int players, out int ready, out _);
                if (players < MinimumArenaPlayers)
                    return Fail("At least two players must be connected before starting.");

                return Fail($"Waiting for every player to be ready ({ready}/{players}).");
            }

            ClearError();
            SetStatus("Starting game…");
            ServerChangeScene(GameplayScene);
            return true;
        }

        /// <summary>Disconnect this client, or stop both halves of a host session.</summary>
        public void Leave()
        {
            if (!HasSession)
            {
                leaveRequested = false;
                sessionAttempted = false;
                ClearError();
                SetStatus("Disconnected.");
                return;
            }

            leaveRequested = true;
            ClearError();
            SetStatus("Disconnecting…");

            try
            {
                if (NetworkServer.active && NetworkClient.active)
                    StopHost();
                else if (NetworkClient.active)
                    StopClient();
                else if (NetworkServer.active)
                    StopServer();
            }
            catch (Exception exception)
            {
                ErrorMessage = "Disconnect failed: " + exception.Message;
            }
            finally
            {
                leaveRequested = false;
                sessionAttempted = false;
                hasConnected = false;
                SetStatus(string.IsNullOrEmpty(ErrorMessage) ? "Disconnected." : "Disconnect failed.");
            }
        }

        /// <summary>Cache the requested name and update the local room object if it already exists.</summary>
        public void SetRequestedPlayerName(string displayName)
        {
            requestedPlayerName = ArenaRoomPlayer.NormalizeDisplayName(displayName, "Player");
            if (NetworkClient.active && NetworkClient.localPlayer != null)
            {
                ArenaRoomPlayer localPlayer = NetworkClient.localPlayer.GetComponent<ArenaRoomPlayer>();
                if (localPlayer != null && localPlayer.isLocalPlayer)
                    localPlayer.CmdSetPlayerName(requestedPlayerName);
            }

            NotifyChanged();
        }

        internal void PublishLocalPlayerName(ArenaRoomPlayer roomPlayer)
        {
            if (roomPlayer != null && roomPlayer.isLocalPlayer)
                roomPlayer.CmdSetPlayerName(requestedPlayerName);
        }

        public override GameObject OnRoomServerCreateRoomPlayer(NetworkConnectionToClient connection)
        {
            if (roomPlayerPrefab == null)
                return null;

            GameObject instance = Instantiate(roomPlayerPrefab.gameObject);
            ArenaRoomPlayer roomPlayer = instance.GetComponent<ArenaRoomPlayer>();
            if (roomPlayer != null)
                roomPlayer.SetServerDisplayName($"Player {roomSlots.Count + 1}");

            return instance;
        }

        public override GameObject OnRoomServerCreateGamePlayer(
            NetworkConnectionToClient connection, GameObject roomPlayerObject)
        {
            var roomPlayer = roomPlayerObject != null ? roomPlayerObject.GetComponent<ArenaRoomPlayer>() : null;
            if (roomPlayer == null || roomPlayer.index < 0 || playerPrefab == null)
            {
                Debug.LogError("Arena spawn requires a valid room-player slot and gameplay prefab.", this);
                return base.OnRoomServerCreateGamePlayer(connection, roomPlayerObject);
            }

            ArenaSpawnPoint selected = null;
            foreach (var point in UnityEngine.Object.FindObjectsByType<ArenaSpawnPoint>())
            {
                if (!point.isActiveAndEnabled || point.slot != roomPlayer.index
                    || (point.gameObject.scene.path != GameplayScene && point.gameObject.scene.name != GameplayScene)) continue;
                if (selected != null)
                {
                    Debug.LogError($"Duplicate ArenaSpawnPoint slot {roomPlayer.index}; using Mirror's fallback spawn.", this);
                    return base.OnRoomServerCreateGamePlayer(connection, roomPlayerObject);
                }
                selected = point;
            }
            if (selected == null)
            {
                Debug.LogError($"Missing ArenaSpawnPoint slot {roomPlayer.index}; using Mirror's fallback spawn.", this);
                return base.OnRoomServerCreateGamePlayer(connection, roomPlayerObject);
            }
            return Instantiate(playerPrefab, selected.transform.position, selected.transform.rotation);
        }

        public override bool OnRoomServerSceneLoadedForPlayer(
            NetworkConnectionToClient connection,
            GameObject roomPlayerObject,
            GameObject gamePlayerObject)
        {
            ArenaRoomPlayer roomPlayer = roomPlayerObject != null
                ? roomPlayerObject.GetComponent<ArenaRoomPlayer>()
                : null;

            if (roomPlayer != null && gamePlayerObject != null)
            {
                ArenaPlayer player = gamePlayerObject.GetComponent<ArenaPlayer>();
                if (player != null)
                    player.ServerSetPlayerName(roomPlayer.PlayerName);
                else
                    Debug.LogError("Arena gameplay prefab must contain ArenaPlayer.", gamePlayerObject);
            }

            return base.OnRoomServerSceneLoadedForPlayer(connection, roomPlayerObject, gamePlayerObject);
        }

        public override void OnRoomServerPlayersReady()
        {
            // Mirror invokes this at the ready barrier; starting remains an explicit host action.
            ClearError();
            SetStatus("Everyone is ready. The host can start the game.");
        }

        public override void OnRoomServerPlayersNotReady()
        {
            SetStatus("Waiting for every player to ready up.");
        }

        public override void OnRoomStartServer()
        {
            // Mirror 96.0.1 retains this manager across sessions; its stop hook
            // clears roomSlots but not these pending/ready/index fields.
            pendingPlayers.Clear();
            clientIndex = 0;
            allPlayersReady = false;
            ClearError();
            SetStatus("Server started.");
        }

        public override void OnRoomStartHost()
        {
            SetStatus("Hosting the lobby.");
        }

        public override void OnRoomStartClient()
        {
            SetStatus(IsHost ? "Host client connected." : "Client started.");
        }

        public override void OnRoomStopHost()
        {
            if (leaveRequested)
                SetStatus("Disconnected.");
        }

        public override void OnRoomStopServer()
        {
            pendingPlayers.Clear();
            clientIndex = 0;
            allPlayersReady = false;
            if (leaveRequested)
                SetStatus("Disconnected.");
        }

        public override void OnRoomStopClient()
        {
            if (leaveRequested)
                SetStatus("Disconnected.");
        }

        public override void OnRoomClientConnect()
        {
            hasConnected = true;
            ClearError();
            SetStatus("Connected. Loading lobby…");
        }

        public override void OnRoomClientDisconnect()
        {
            if (leaveRequested)
            {
                SetStatus("Disconnected.");
            }
            else if (sessionAttempted)
            {
                string reason = hasConnected
                    ? "Connection to the host was lost."
                    : "Could not connect to the host. Check the address and make sure the host is running.";
                SetFailure(reason);
            }

            sessionAttempted = false;
            hasConnected = false;
        }

        public override void OnRoomServerConnect(NetworkConnectionToClient connection)
        {
            SetStatus("A player connected.");
        }

        public override void OnRoomServerDisconnect(NetworkConnectionToClient connection)
        {
            if (!leaveRequested)
                SetStatus("A player disconnected. Check readiness before starting.");
        }

        public override void OnRoomServerSceneChanged(string sceneName)
        {
            SetStatus(Utils.IsSceneActive(RoomScene)
                ? "Lobby ready."
                : Utils.IsSceneActive(GameplayScene) ? "Game in progress." : "Scene changed.");
        }

        public override void OnRoomClientSceneChanged()
        {
            SetStatus(IsRoomScene ? "Lobby ready." : IsGameplayScene ? "Game in progress." : "Scene changed.");
        }

        private bool CanStartSession(out string error)
        {
            if (HasSession)
            {
                error = "A network session is already active.";
                return false;
            }

            if (transport == null)
            {
                error = "No Mirror transport is assigned. Configure KCP on the ArenaRoomManager.";
                return false;
            }

            if (roomPlayerPrefab == null || roomPlayerPrefab.GetComponent<ArenaRoomPlayer>() == null)
            {
                error = "Assign a room-player prefab with ArenaRoomPlayer and NetworkIdentity.";
                return false;
            }

            if (playerPrefab == null)
            {
                error = "Assign the ArenaPlayer gameplay prefab.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(RoomScene) || string.IsNullOrWhiteSpace(GameplayScene))
            {
                error = "Assign both the lobby and gameplay scene paths.";
                return false;
            }

            if (!IsRoomScene || NetworkServer.isLoadingScene || NetworkClient.isLoadingScene)
            {
                error = "Wait for the lobby scene to finish loading before starting a session.";
                return false;
            }

            if (maxConnections < MinimumArenaPlayers)
            {
                error = "The connection limit must allow at least two players.";
                return false;
            }

            if (playerPrefab.GetComponent<ArenaPlayer>() == null)
            {
                error = "The gameplay prefab must contain ArenaPlayer.";
                return false;
            }

            error = null;
            return true;
        }

        private void CountReadyPlayers(out int players, out int ready, out bool completeRoster)
        {
            players = 0;
            ready = 0;
            completeRoster = NetworkServer.active;

            if (!NetworkServer.active)
                return;

            foreach (NetworkConnectionToClient connection in NetworkServer.connections.Values)
            {
                if (connection == null || !connection.isAuthenticated || !connection.isReady
                    || connection.identity == null)
                {
                    completeRoster = false;
                    continue;
                }

                ArenaRoomPlayer roomPlayer = connection.identity.GetComponent<ArenaRoomPlayer>();
                if (roomPlayer == null)
                {
                    completeRoster = false;
                    continue;
                }

                players++;
                if (roomPlayer.readyToBegin)
                    ready++;
            }
        }

        private bool Fail(string message)
        {
            SetFailure(message);
            return false;
        }

        private void SetFailure(string message)
        {
            ErrorMessage = string.IsNullOrWhiteSpace(message) ? "The requested action failed." : message;
            StatusMessage = "Action needed.";
            NotifyChanged();
        }

        private void ClearError()
        {
            ErrorMessage = string.Empty;
        }

        private void SetStatus(string message)
        {
            StatusMessage = message ?? string.Empty;
            NotifyChanged();
        }

        private void NotifyChanged()
        {
            StateChanged?.Invoke();
        }
    }
}
