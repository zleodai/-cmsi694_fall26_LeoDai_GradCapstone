using Mirror;
using PlaytestOps.RuntimeStreaming;
using UnityEngine;
using UnityEngine.InputSystem;

namespace PlaytestOps.Arena
{
    /// <summary>Small fixture lobby and gameplay HUD, hosted beside the persistent room manager.</summary>
    public sealed class ArenaLobbyUI : MonoBehaviour
    {
        private const float ReferenceWidth = 1280f;
        private const float ReferenceHeight = 720f;

        [SerializeField] private string displayName = "Player";
        [SerializeField] private string hostAddress = "127.0.0.1";

        private ArenaRoomManager manager;
        private GUIStyle titleStyle;
        private GUIStyle subtitleStyle;
        private GUIStyle bodyStyle;
        private GUIStyle smallStyle;
        private GUIStyle buttonStyle;
        private GUIStyle fieldStyle;
        private bool previousGameplayScene;
        private bool cursorUnlocked = true;
        private ArenaPlayer inputStatePlayer;
        private bool inputStateKnown;
        private bool appliedInputEnabled;
        private string dismissedError = string.Empty;

        private void Awake()
        {
            manager = GetComponent<ArenaRoomManager>();
            previousGameplayScene = manager != null && manager.IsGameplayScene;
        }

        private void Update()
        {
            ResolveManager();
            if (manager == null)
                return;

            if (string.IsNullOrEmpty(manager.ErrorMessage))
                dismissedError = string.Empty;

            bool gameplayScene = manager.IsGameplayScene;
            if (gameplayScene != previousGameplayScene)
            {
                previousGameplayScene = gameplayScene;
                SetCursorUnlocked(!gameplayScene);
            }

            if (gameplayScene && Keyboard.current != null && Keyboard.current.escapeKey.wasPressedThisFrame)
                SetCursorUnlocked(!cursorUnlocked);
            else
                ApplyCursorAndInput();
        }

        private void OnGUI()
        {
            EnsureStyles();
            Matrix4x4 previousMatrix = GUI.matrix;
            float scale = Mathf.Min(Screen.width / ReferenceWidth, Screen.height / ReferenceHeight);
            float offsetX = (Screen.width - ReferenceWidth * scale) * 0.5f;
            float offsetY = (Screen.height - ReferenceHeight * scale) * 0.5f;
            GUI.matrix = Matrix4x4.TRS(new Vector3(offsetX, offsetY, 0f), Quaternion.identity,
                new Vector3(scale, scale, 1f));

            ResolveManager();
            if (manager == null)
            {
                DrawPanel(new Rect(280, 230, 720, 240), new Color(0.04f, 0.07f, 0.11f, 0.96f));
                GUI.Label(new Rect(330, 270, 620, 45), "Arena network manager is unavailable", titleStyle);
                GUI.Label(new Rect(330, 330, 620, 70),
                    "Add ArenaLobbyUI to the persistent ArenaRoomManager object.", bodyStyle);
            }
            else if (manager.IsGameplayScene)
            {
                DrawGameplayHud();
            }
            else
            {
                DrawLobby();
            }

            GUI.matrix = previousMatrix;
        }

        private void DrawLobby()
        {
            DrawPanel(new Rect(315, 35, 650, 82), new Color(0.035f, 0.075f, 0.12f, 0.96f));
            GUI.Label(new Rect(350, 48, 580, 40), "PLAYTESTOPS ARENA", titleStyle);
            GUI.Label(new Rect(350, 87, 580, 24), "KCP local multiplayer fixture", subtitleStyle);

            if (!manager.HasSession)
            {
                DrawPanel(new Rect(315, 145, 650, 390), new Color(0.045f, 0.065f, 0.09f, 0.96f));
                GUI.Label(new Rect(355, 170, 570, 32), "Create or join a lobby", subtitleStyle);
                GUI.Label(new Rect(355, 220, 160, 26), "Display name", bodyStyle);
                displayName = GUI.TextField(new Rect(530, 217, 390, 34), displayName, 48, fieldStyle);
                GUI.Label(new Rect(355, 275, 160, 26), "Host address", bodyStyle);
                hostAddress = GUI.TextField(new Rect(530, 272, 390, 34), hostAddress, 128, fieldStyle);

                DrawActionButton(new Rect(355, 340, 270, 58), "HOST LOBBY", true,
                    new Color(0.10f, 0.43f, 0.65f), () => manager.Host(displayName));
                DrawActionButton(new Rect(650, 340, 270, 58), "JOIN LOBBY", true,
                    new Color(0.15f, 0.48f, 0.40f), () => manager.Join(hostAddress, displayName));
                GUI.Label(new Rect(355, 423, 565, 36), "A host must be running at the same address and port.", smallStyle);
            }
            else
            {
                DrawPanel(new Rect(240, 145, 800, 430), new Color(0.045f, 0.065f, 0.09f, 0.96f));
                GUI.Label(new Rect(280, 166, 490, 34), manager.IsRoomScene ? "Lobby roster" : "Connecting to lobby…", subtitleStyle);
                GUI.Label(new Rect(800, 170, 195, 28), RoomSummary(), smallStyle);

                if (manager.IsRoomScene)
                    DrawRoster();
                else
                    GUI.Label(new Rect(280, 225, 700, 70), "Waiting for the lobby scene and player slot…", bodyStyle);

                ArenaRoomPlayer localRoomPlayer = GetLocalRoomPlayer();
                if (manager.IsRoomScene && localRoomPlayer != null)
                {
                    DrawActionButton(new Rect(280, 475, 210, 55),
                        localRoomPlayer.readyToBegin ? "SET NOT READY" : "READY UP", true,
                        localRoomPlayer.readyToBegin ? new Color(0.38f, 0.30f, 0.19f) : new Color(0.15f, 0.48f, 0.40f),
                        () => manager.SetLocalReady(!localRoomPlayer.readyToBegin));
                }
                else
                {
                    GUI.Label(new Rect(280, 488, 390, 26), "Your lobby slot is loading…", smallStyle);
                }

                if (manager.IsHost)
                {
                    DrawActionButton(new Rect(520, 475, 250, 55), StartButtonLabel(), manager.CanStartGame,
                        new Color(0.10f, 0.43f, 0.65f), () => manager.TryStartGame());
                }
                else
                {
                    GUI.Label(new Rect(520, 488, 340, 26), "Waiting for the host to start…", smallStyle);
                }

                DrawActionButton(new Rect(810, 475, 185, 55), "LEAVE LOBBY", true,
                    new Color(0.39f, 0.20f, 0.22f), LeaveSession);
            }

            DrawStatusAndError(new Rect(315, 550, 650, 125));
        }

        private void DrawRoster()
        {
            var slots = manager.roomSlots;
            int count = slots != null ? slots.Count : 0;
            if (count == 0)
            {
                GUI.Label(new Rect(280, 225, 700, 45), "Waiting for players to connect…", bodyStyle);
                return;
            }

            int visibleCount = Mathf.Min(count, 4);
            foreach (NetworkRoomPlayer roomSlot in slots)
            {
                ArenaRoomPlayer player = roomSlot as ArenaRoomPlayer;
                if (player == null || player.index < 0 || player.index >= visibleCount)
                    continue;

                float y = 220 + player.index * 57;
                DrawPanel(new Rect(275, y, 720, 48), new Color(0.085f, 0.12f, 0.16f, 0.92f));
                string tags = player.IsHostPlayer ? "  • HOST" : string.Empty;
                if (player.isLocalPlayer)
                    tags += "  • YOU";
                GUI.Label(new Rect(295, y + 9, 485, 30), $"P{player.index + 1}  {player.PlayerName}{tags}", bodyStyle);
                string ready = player.readyToBegin ? "READY" : "NOT READY";
                GUI.Label(new Rect(800, y + 9, 175, 30), ready, player.readyToBegin ? subtitleStyle : smallStyle);
            }
        }

        private void DrawGameplayHud()
        {
            ArenaPlayer player = GetLocalArenaPlayer();
            // The optional input-to-video marker owns the top-left pixels at every resolution.
            const float panelX = ReferenceWidth - 330f - 22f;
            const float labelX = panelX + 20f;
            DrawPanel(new Rect(panelX, 22, 330, 136), new Color(0.025f, 0.045f, 0.065f, 0.78f));
            if (player != null)
            {
                GUI.Label(new Rect(labelX, 37, 290, 30), player.PlayerName, subtitleStyle);
                GUI.Label(new Rect(labelX, 75, 290, 28), $"HEALTH   {player.Health} / {ArenaPlayer.MaximumHealth}", bodyStyle);
                GUI.Label(new Rect(labelX, 111, 290, 28), $"KILLS   {player.Kills}       DEATHS   {player.Deaths}", bodyStyle);
            }
            else
            {
                GUI.Label(new Rect(labelX, 42, 290, 30), "Spawning player…", subtitleStyle);
                GUI.Label(new Rect(labelX, 82, 290, 28), "Waiting for your local avatar", smallStyle);
            }

            GUI.Label(new Rect(620, 345, 40, 30), "+", titleStyle);
            if (!ArenaStreamingSession.Active)
                GUI.Label(new Rect(420, 650, 440, 28),
                    cursorUnlocked ? "Cursor free — press ESC to lock and aim" : "Press ESC to release the cursor",
                    smallStyle);

            if (cursorUnlocked)
            {
                DrawPanel(new Rect(390, 455, 500, 135), new Color(0.025f, 0.045f, 0.065f, 0.9f));
                GUI.Label(new Rect(420, 472, 440, 32), "CURSOR UNLOCKED", subtitleStyle);
                GUI.Label(new Rect(420, 510, 440, 26), "Movement and firing are paused while the cursor is free.", smallStyle);
                DrawActionButton(new Rect(530, 548, 220, 40), "LEAVE MATCH", true,
                    new Color(0.39f, 0.20f, 0.22f), LeaveSession);
            }

            if (!string.IsNullOrEmpty(manager.ErrorMessage))
                DrawError(new Rect(22, 610, 390, 72));
        }

        private void DrawStatusAndError(Rect bounds)
        {
            GUI.Label(new Rect(bounds.x + 18, bounds.y, bounds.width - 36, 30), manager.StatusMessage, smallStyle);
            if (!string.IsNullOrEmpty(manager.ErrorMessage))
                DrawError(new Rect(bounds.x + 18, bounds.y + 34, bounds.width - 36, 48));
        }

        private void DrawError(Rect rect)
        {
            if (string.IsNullOrEmpty(manager.ErrorMessage) || manager.ErrorMessage == dismissedError)
                return;

            DrawPanel(rect, new Color(0.32f, 0.095f, 0.10f, 0.95f));
            GUI.Label(new Rect(rect.x + 12, rect.y + 5, rect.width - 125, rect.height - 10), manager.ErrorMessage, smallStyle);
            if (GUI.Button(new Rect(rect.xMax - 104, rect.y + 8, 92, rect.height - 16), "DISMISS", buttonStyle))
                dismissedError = manager.ErrorMessage;
        }

        private void DrawActionButton(Rect rect, string label, bool enabled, Color tint, System.Action action)
        {
            bool oldEnabled = GUI.enabled;
            Color oldBackground = GUI.backgroundColor;
            GUI.enabled = oldEnabled && enabled;
            GUI.backgroundColor = tint;
            bool clicked = GUI.Button(rect, label, buttonStyle);
            GUI.backgroundColor = oldBackground;
            GUI.enabled = oldEnabled;
            if (clicked)
                action?.Invoke();
        }

        private void DrawPanel(Rect rect, Color color)
        {
            Color oldColor = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = oldColor;
        }

        private string RoomSummary()
        {
            int slots = manager.roomSlots != null ? manager.roomSlots.Count : 0;
            int ready = 0;
            if (manager.roomSlots != null)
            {
                foreach (NetworkRoomPlayer item in manager.roomSlots)
                    if (item != null && item.readyToBegin)
                        ready++;
            }
            return $"{slots} / {manager.maxConnections} players  •  {ready} ready";
        }

        private string StartButtonLabel()
        {
            int players = manager.roomSlots != null ? manager.roomSlots.Count : 0;
            int ready = 0;
            if (manager.roomSlots != null)
            {
                foreach (NetworkRoomPlayer item in manager.roomSlots)
                    if (item != null && item.readyToBegin)
                        ready++;
            }
            return manager.CanStartGame ? "START GAME" : $"WAITING  {ready}/{players} READY";
        }

        private ArenaRoomPlayer GetLocalRoomPlayer()
        {
            return NetworkClient.localPlayer != null
                ? NetworkClient.localPlayer.GetComponent<ArenaRoomPlayer>()
                : null;
        }

        private ArenaPlayer GetLocalArenaPlayer()
        {
            return NetworkClient.localPlayer != null
                ? NetworkClient.localPlayer.GetComponent<ArenaPlayer>()
                : null;
        }

        private void LeaveSession()
        {
            ArenaPlayer player = GetLocalArenaPlayer();
            if (player != null)
                player.SetInputEnabled(true);
            cursorUnlocked = true;
            StreamingInput.SetMouseLockRequested(ArenaStreamingSession.Active ? (bool?)false : null);
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
            manager.Leave();
        }

        private void SetCursorUnlocked(bool unlocked)
        {
            cursorUnlocked = unlocked;
            ApplyCursorAndInput();
        }

        private void ApplyCursorAndInput()
        {
            bool gameplayScene = manager != null && manager.IsGameplayScene;
            // Streamed players keep the native OS cursor free; publish game intent separately.
            StreamingInput.SetMouseLockRequested(ArenaStreamingSession.Active
                ? (bool?)(gameplayScene && !cursorUnlocked) : null);
            bool shouldEnableInput = !gameplayScene || !cursorUnlocked;
            ArenaPlayer player = GetLocalArenaPlayer();
            if (player != inputStatePlayer || !inputStateKnown || shouldEnableInput != appliedInputEnabled)
            {
                if (player != null)
                    player.SetInputEnabled(shouldEnableInput);
                inputStatePlayer = player;
                appliedInputEnabled = shouldEnableInput;
                inputStateKnown = true;
            }

            Cursor.lockState = gameplayScene && !cursorUnlocked && !ArenaStreamingSession.Active ? CursorLockMode.Locked : CursorLockMode.None;
            Cursor.visible = !gameplayScene || cursorUnlocked || ArenaStreamingSession.Active;
        }

        private void ResolveManager()
        {
            if (manager == null)
                manager = GetComponent<ArenaRoomManager>() ?? NetworkManager.singleton as ArenaRoomManager;
        }

        private void EnsureStyles()
        {
            if (titleStyle != null || GUI.skin == null)
                return;

            titleStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter,
                fontSize = 30,
                fontStyle = FontStyle.Bold
            };
            titleStyle.normal.textColor = new Color(0.88f, 0.95f, 1f);

            subtitleStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleLeft,
                fontSize = 20,
                fontStyle = FontStyle.Bold
            };
            subtitleStyle.normal.textColor = new Color(0.48f, 0.82f, 1f);

            bodyStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleLeft,
                fontSize = 18,
                wordWrap = true
            };
            bodyStyle.normal.textColor = new Color(0.89f, 0.92f, 0.95f);

            smallStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleLeft,
                fontSize = 15,
                wordWrap = true
            };
            smallStyle.normal.textColor = new Color(0.71f, 0.78f, 0.84f);

            buttonStyle = new GUIStyle(GUI.skin.button)
            {
                alignment = TextAnchor.MiddleCenter,
                fontSize = 17,
                fontStyle = FontStyle.Bold
            };

            fieldStyle = new GUIStyle(GUI.skin.textField)
            {
                alignment = TextAnchor.MiddleLeft,
                fontSize = 18
            };
        }

        private void OnDestroy()
        {
            StreamingInput.SetMouseLockRequested(null);
            ArenaPlayer player = GetLocalArenaPlayer();
            if (player != null)
                player.SetInputEnabled(true);
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }
    }
}
