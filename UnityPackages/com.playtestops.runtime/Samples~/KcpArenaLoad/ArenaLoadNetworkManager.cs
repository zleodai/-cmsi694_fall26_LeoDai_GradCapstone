using System.Collections.Generic;
using Mirror;
using PlaytestOps.Arena;
using UnityEngine;

namespace PlaytestOps.Samples.Load {
    /// <summary>Owns gameplay admission and spawning for the opted-in arena load session.</summary>
    public sealed class ArenaLoadNetworkManager : NetworkManager {
        // The sample arena's floor and spawn layout are the fixture limit. This is not a verified capacity.
        public const int Maximum_Fixture_Players = 128;
        private const int Spawn_Grid_Width = 17;
        private const float Spawn_Grid_Spacing = 1.25f;
        private const float Spawn_Height = 0.15f;

        private readonly Dictionary<int, int> connectionSlots = new();
        private readonly List<Vector3> spawnPositions = new();

        public int DisconnectCount { get; private set; }
        public string LastDisconnect { get; private set; }

        public int ReadyPlayers {
            get {
                int count = 0;
                foreach (NetworkConnectionToClient connection in NetworkServer.connections.Values) {
                    if (connection.isAuthenticated && connection.isReady &&
                        connection.identity != null && connection.identity.TryGetComponent<ArenaPlayer>(out _))
                        count++;
                }
                return count;
            }
        }

        public override void OnStopServer() {
            connectionSlots.Clear();
            spawnPositions.Clear();
            base.OnStopServer();
        }

        public override void OnStartServer() {
            base.OnStartServer();
            // Spread the initial spawns over a deterministic permutation of cells on the authored floor.
            int cellCount = Spawn_Grid_Width * Spawn_Grid_Width;
            int halfWidth = Spawn_Grid_Width / 2;
            for (int index = 0; index < cellCount; index++) {
                int cell = (index * 83 + 18) % cellCount;
                var position = new Vector3(
                    (cell % Spawn_Grid_Width - halfWidth) * Spawn_Grid_Spacing,
                    Spawn_Height,
                    (cell / Spawn_Grid_Width - halfWidth) * Spawn_Grid_Spacing);
                if (IsSpawnClear(position)) spawnPositions.Add(position);
            }

            Debug.Log($"[PlaytestOps] Arena load host prepared {spawnPositions.Count} spawn positions for {maxConnections} players.");
        }

        public override void OnServerAddPlayer(NetworkConnectionToClient connection) {
            if (!Utils.IsSceneActive(onlineScene) || connectionSlots.Count >= maxConnections) {
                connection.Disconnect();
                return;
            }

            int slot = 0;
            while (connectionSlots.ContainsValue(slot)) slot++;
            int startIndex = (slot * 17) % Mathf.Max(1, spawnPositions.Count);
            for (int offset = 0; offset < spawnPositions.Count; offset++) {
                var position = spawnPositions[(startIndex + offset) % spawnPositions.Count];
                if (!IsSpawnClear(position)) continue;
                var facing = new Vector3(-position.x, 0, -position.z);
                var rotation = facing.sqrMagnitude > 0 ? Quaternion.LookRotation(facing) : Quaternion.identity;
                var playerObject = Instantiate(playerPrefab, position, rotation);
                var player = playerObject.GetComponent<ArenaPlayer>();
                string name = slot == 0 ? "Host" : $"Load Player {slot + 1}";
                player.ServerSetPlayerName(name);
                playerObject.name = name;
                if (NetworkServer.AddPlayerForConnection(connection, playerObject)) {
                    connectionSlots.Add(connection.connectionId, slot);
                    return;
                }

                Destroy(playerObject);
                break;
            }

            Debug.LogError($"[PlaytestOps] No clear arena spawn for connection {connection.connectionId}.");
            connection.Disconnect();
        }

        public override void OnServerDisconnect(NetworkConnectionToClient connection) {
            if (connectionSlots.Remove(connection.connectionId, out int slot)) {
                DisconnectCount++;
                LastDisconnect = slot == 0 ? "Host" : $"Load Player {slot + 1}";
            }
            base.OnServerDisconnect(connection);
        }

        private bool IsSpawnClear(Vector3 position) {
            var controller = playerPrefab.GetComponent<CharacterController>();
            var center = position + controller.center;
            float halfSegment = Mathf.Max(0, controller.height / 2 - controller.radius);
            return !Physics.CheckCapsule(center - Vector3.up * halfSegment, center + Vector3.up * halfSegment,
                controller.radius, Physics.AllLayers, QueryTriggerInteraction.Ignore);
        }
    }
}
