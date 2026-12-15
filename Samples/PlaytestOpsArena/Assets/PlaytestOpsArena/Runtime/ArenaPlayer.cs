using System;
using System.Collections.Generic;
using Mirror;
using PlaytestOps.RuntimeStreaming;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;

namespace PlaytestOps.Arena {
    [DisallowMultipleComponent]
    [RequireComponent(typeof(NetworkIdentity), typeof(CharacterController))]
    public sealed class ArenaPlayer : NetworkBehaviour {
        public Transform viewPivot;
        public Camera playerCamera;
        public Transform muzzle;
        public Renderer bodyRenderer;
        public Material tracerMaterial;

        [Header("Movement and weapon")]
        [SerializeField] private float moveSpeed = 5f;
        [SerializeField] private float mouseSensitivity = 0.12f;
        [SerializeField] private float gravity = -20f;
        [SerializeField] private float shotsPerSecond = 5f;
        [SerializeField] private float weaponRange = 100f;
        [SerializeField] private float respawnDelay = 3f;

        public const int MaximumHealth = 100;
        public const int ShotDamage = 25;
        public const float InputSilenceTimeout = 0.35f;
        public const string TestInputFlag = "-arena-test-input";
        private const float InputSendInterval = 1f / 30f;
        private const float MaximumTurnSpeed = 720f;

        [SyncVar] private int health = MaximumHealth;
        [SyncVar] private string playerName = "Player";
        [SyncVar] private int kills;
        [SyncVar] private int deaths;
        [SyncVar(hook = nameof(OnDeadChanged))] private bool dead;
        [SyncVar] private int shotsFired;
        [SyncVar] private int hitsDealt;
        [SyncVar] private int damageDealt;
        [SyncVar] private int respawnCount;
        [SyncVar] private int acceptedInputCount;
        [SyncVar] private int rejectedInputCount;
        [SyncVar] private float serverPitch;
        [SyncVar] private double respawnAt;
        [SyncVar] private uint lastHitNetId;

        private CharacterController controller;
        private NetworkTransformReliable transformSync;
        private AudioListener listener;
        private readonly List<Renderer> bodyRenderers = new();
        private readonly List<ShadowCastingMode> bodyShadowModes = new();
        private Renderer[] presentationRenderers;
        private static ArenaPlayer cursorOwner;
        private bool ownerPresentation;
        private bool localInputEnabled = true;
        private float localYaw;
        private float localPitch;
        private uint inputSequence;
        private double nextInputSend;
        private Vector2 serverMove;
        private bool serverFire;
        private float requestedYaw;
        private float requestedPitch;
        private float verticalVelocity;
        private double lastServerInput = double.NegativeInfinity;
        private double nextShot;
        private uint lastSequence;
        private bool hasSequence;
        private NetworkConnectionToClient inputOwner;
        private double inputTokenTime;
        private double inputTokens = 8;
        private Vector3 spawnPosition;
        private Quaternion spawnRotation;
        private bool testInputAllowed;
        private bool usingTestInput;
        private Vector2 testMove;
        private Vector2 testLook;
        private bool testFire;

        public int Health => health;
        public string PlayerName => playerName;
        public int Kills => kills;
        public int Deaths => deaths;
        public bool IsDead => dead;
        public int ShotsFired => shotsFired;
        public int HitsDealt => hitsDealt;
        public int DamageDealt => damageDealt;
        public int RespawnCount => respawnCount;
        public int AcceptedInputCount => acceptedInputCount;
        public int RejectedInputCount => rejectedInputCount;
        public double RespawnAt => respawnAt;
        public uint LastHitNetId => lastHitNetId;
        public int TracersObserved { get; private set; }
        public int InputSamplesSent { get; private set; }
        public int RejectedTestInputCount { get; private set; }
        public Vector3 LastShotStart { get; private set; }
        public Vector3 LastShotEnd { get; private set; }
        public bool TestInputAllowed => testInputAllowed;
        public bool UsingTestInput => usingTestInput;
        public bool LocalInputActive => isClient && isOwned && localInputEnabled && !dead;
        public float ViewYaw => isOwned ? localYaw : transform.eulerAngles.y;
        public float ViewPitch => isOwned ? localPitch : serverPitch;
        public Vector2 LastServerMove => serverMove;
        public double LastServerInputAge => NetworkTime.time - lastServerInput;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => cursorOwner = null;

        private void Awake() {
            controller = GetComponent<CharacterController>();
            transformSync = GetComponent<NetworkTransformReliable>();
            if (playerCamera == null) playerCamera = GetComponentInChildren<Camera>(true);
            if (viewPivot == null && playerCamera != null) viewPivot = playerCamera.transform;
            if (playerCamera != null) listener = playerCamera.GetComponent<AudioListener>();
            presentationRenderers = GetComponentsInChildren<Renderer>(true);
            foreach (Renderer item in presentationRenderers) {
                if (viewPivot != null && (item.transform == viewPivot || item.transform.IsChildOf(viewPivot))) continue;
                bodyRenderers.Add(item);
                bodyShadowModes.Add(item.shadowCastingMode);
            }
            string[] arguments = Environment.GetCommandLineArgs();
            testInputAllowed = Array.Exists(arguments,
                argument => string.Equals(argument, TestInputFlag, StringComparison.OrdinalIgnoreCase));
            for (int index = 0; index + 1 < arguments.Length; index++) {
                if (arguments[index] == "--arena-test-dir" && !string.IsNullOrWhiteSpace(arguments[index + 1])
                    && !arguments[index + 1].StartsWith("--", StringComparison.Ordinal)) testInputAllowed = true;
            }
            controller.enabled = false;
            syncDirection = SyncDirection.ServerToClient;
            syncInterval = 0.05f;
            if (transformSync != null) {
                transformSync.syncDirection = SyncDirection.ServerToClient;
                transformSync.useFixedUpdate = false;
            }
            SetOwnerPresentation(false);
        }

        public override void OnStartServer() {
            spawnPosition = transform.position;
            spawnRotation = transform.rotation;
            requestedYaw = spawnRotation.eulerAngles.y;
            health = MaximumHealth;
            controller.enabled = true;
            verticalVelocity = -2f;
            inputTokenTime = NetworkTime.time;
        }

        [Server]
        public void ServerSetPlayerName(string value) {
            string clean = string.IsNullOrWhiteSpace(value) ? "Player" : value.Trim();
            clean = clean.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
            playerName = clean.Length <= 24 ? clean : clean.Substring(0, 24);
        }

        public override void OnStartClient() {
            controller.enabled = isServer && !dead;
            RefreshOwnerPresentation();
        }

        public override void OnStartAuthority() {
            localYaw = transform.eulerAngles.y;
            localPitch = serverPitch;
            nextInputSend = 0;
            RefreshOwnerPresentation();
        }

        public override void OnStartLocalPlayer() => RefreshOwnerPresentation();

        public override void OnStopAuthority() {
            ClearTestInput();
            SetOwnerPresentation(false);
        }

        public override void OnStopClient() {
            ClearTestInput();
            SetOwnerPresentation(false);
        }

        public override void OnStopServer() {
            ClearServerInput();
            controller.enabled = false;
        }

        private void OnDisable() {
            ClearTestInput();
            SetOwnerPresentation(false);
        }

        private void OnDestroy() => SetOwnerPresentation(false);

        private void OnApplicationFocus(bool focused) {
            if (!isClient || !isOwned) return;
            if (focused) RefreshOwnerPresentation();
            else if (!usingTestInput && NetworkClient.ready) {
                // Release a physical hold promptly. Opt-in virtual devices may submit again in Update.
                CmdSubmitInput(++inputSequence, Vector2.zero, localYaw, localPitch, false);
                InputSamplesSent++;
                nextInputSend = 0;
            }
        }

        private void RefreshOwnerPresentation() => SetOwnerPresentation(isClient && isOwned);

        private void SetOwnerPresentation(bool ownsPlayer) {
            ownerPresentation = ownsPlayer;
            if (playerCamera != null) playerCamera.enabled = ownsPlayer;
            if (listener != null) listener.enabled = ownsPlayer;
            for (int index = 0; index < bodyRenderers.Count; index++)
                if (bodyRenderers[index] != null)
                    bodyRenderers[index].shadowCastingMode = ownsPlayer ? ShadowCastingMode.ShadowsOnly : bodyShadowModes[index];
            SetVisualsAlive(!dead);
            if (ownsPlayer && localInputEnabled && !(ArenaStreamingSession.Active || StreamingInput.Active)) {
                cursorOwner = this;
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
            }
            else if (cursorOwner == this) {
                cursorOwner = null;
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }
        }

        /// <summary>Optional local UI pause. It never grants input to another player's object.</summary>
        public void SetInputEnabled(bool enabled) {
            if (!isClient || !isOwned) return;
            localInputEnabled = enabled;
            if (!enabled) ClearTestInput();
            RefreshOwnerPresentation();
            nextInputSend = 0;
        }

        /// <summary>Opt-in held input: move is local X/Z; look is yaw/pitch degrees per second.</summary>
        public bool SetTestInput(Vector2 move, Vector2 look, bool fire) {
            if (!testInputAllowed || !isClient || !isOwned || dead || !Finite(move) || !Finite(look)) {
                RejectedTestInputCount++;
                return false;
            }
            usingTestInput = true;
            testMove = Vector2.ClampMagnitude(move, 1f);
            testLook = Vector2.ClampMagnitude(look, MaximumTurnSpeed);
            testFire = fire;
            return true;
        }

        public void ClearTestInput() {
            usingTestInput = false;
            testMove = testLook = Vector2.zero;
            testFire = false;
        }

        private void Update() {
            if (!isClient || !isOwned) return;
            Vector2 move = Vector2.zero;
            Vector2 angularDelta = Vector2.zero;
            bool fire = false;
            if (LocalInputActive) {
                if (usingTestInput) {
                    move = testMove;
                    angularDelta = testLook * Time.unscaledDeltaTime;
                    fire = testFire;
                }
                else {
                    bool streaming = ArenaStreamingSession.Active || StreamingInput.Active;
                    bool remoteControl = streaming && StreamingInput.HasControl;
                    Keyboard keyboard = streaming ? StreamingInput.Keyboard : Keyboard.current;
                    if (keyboard != null && (streaming ? remoteControl : Application.isFocused || (testInputAllowed && !keyboard.native))) {
                        move.x = (keyboard.dKey.isPressed ? 1f : 0f) - (keyboard.aKey.isPressed ? 1f : 0f);
                        move.y = (keyboard.wKey.isPressed ? 1f : 0f) - (keyboard.sKey.isPressed ? 1f : 0f);
                    }
                    Mouse mouse = streaming ? StreamingInput.Mouse : Mouse.current;
                    if (mouse != null && (streaming ? remoteControl : Application.isFocused || (testInputAllowed && !mouse.native))) {
                        Vector2 delta = mouse.delta.ReadValue() * mouseSensitivity;
                        angularDelta = new Vector2(delta.x, -delta.y);
                        fire = mouse.leftButton.isPressed;
                    }
                }
                localYaw = Mathf.Repeat(localYaw + angularDelta.x, 360f);
                localPitch = Mathf.Clamp(localPitch + angularDelta.y, -85f, 85f);
            }

            double now = NetworkTime.localTime;
            if (!NetworkClient.ready || now < nextInputSend) return;
            nextInputSend = now + InputSendInterval;
            CmdSubmitInput(++inputSequence, Vector2.ClampMagnitude(move, 1f), localYaw, localPitch, fire);
            InputSamplesSent++;
        }

        private void LateUpdate() {
            if (viewPivot == null) return;
            if (ownerPresentation)
                viewPivot.rotation = Quaternion.Euler(localPitch, localYaw, 0f);
            else viewPivot.localRotation = Quaternion.Euler(serverPitch, 0f, 0f);
        }

        [Command(channel = Channels.Unreliable)]
        private void CmdSubmitInput(uint sequence, Vector2 move, float yaw, float pitch, bool fire,
            NetworkConnectionToClient sender = null) {
            if (sender == null || sender != connectionToClient || !Finite(move) || !Finite(yaw) || !Finite(pitch)) {
                rejectedInputCount++;
                return;
            }
            double now = NetworkTime.time;
            if (inputOwner != sender) {
                inputOwner = sender;
                hasSequence = false;
                inputTokens = 8;
                inputTokenTime = now;
            }
            inputTokens = Math.Min(8, inputTokens + Math.Max(0, now - inputTokenTime) * 60);
            inputTokenTime = now;
            if (inputTokens < 1 || (hasSequence && unchecked((int)(sequence - lastSequence)) <= 0)) {
                rejectedInputCount++;
                return;
            }
            inputTokens--;
            hasSequence = true;
            lastSequence = sequence;
            lastServerInput = now;
            acceptedInputCount++;
            serverMove = dead ? Vector2.zero : Vector2.ClampMagnitude(move, 1f);
            serverFire = !dead && fire;
            requestedYaw = Mathf.Repeat(yaw, 360f);
            requestedPitch = Mathf.Clamp(pitch, -85f, 85f);
        }

        private void FixedUpdate() {
            if (!isServer) return;
            double now = NetworkTime.time;
            if (dead) {
                if (now >= respawnAt) Respawn();
                return;
            }
            if (now - lastServerInput > InputSilenceTimeout) ClearServerInput();
            float dt = Time.fixedDeltaTime;
            float yaw = Mathf.MoveTowardsAngle(transform.eulerAngles.y, requestedYaw, MaximumTurnSpeed * dt);
            transform.rotation = Quaternion.Euler(0f, yaw, 0f);
            serverPitch = Mathf.MoveTowards(serverPitch, requestedPitch, MaximumTurnSpeed * dt);
            if (controller.enabled) {
                if (controller.isGrounded && verticalVelocity < 0f) verticalVelocity = -2f;
                verticalVelocity = Mathf.Max(verticalVelocity + gravity * dt, -50f);
                Vector3 motion = transform.TransformDirection(new Vector3(serverMove.x, 0f, serverMove.y))
                    * Mathf.Clamp(moveSpeed, 0f, 10f);
                motion.y = verticalVelocity;
                CollisionFlags flags = controller.Move(motion * dt);
                if ((flags & CollisionFlags.Above) != 0 && verticalVelocity > 0f) verticalVelocity = 0f;
            }
            if (transform.position.y < -20f) {
                Die(null);
                return;
            }
            if (serverFire && now >= nextShot) {
                nextShot = now + 1d / Mathf.Clamp(shotsPerSecond, 1f, 10f);
                FireShot();
            }
        }

        private void ClearServerInput() {
            serverMove = Vector2.zero;
            serverFire = false;
        }

        [Server]
        private void FireShot() {
            Vector3 origin = viewPivot != null ? viewPivot.position : transform.position + Vector3.up * 1.6f;
            Vector3 direction = Quaternion.Euler(serverPitch, transform.eulerAngles.y, 0f) * Vector3.forward;
            float distance = Mathf.Clamp(weaponRange, 1f, 200f);
            RaycastHit[] hits = Physics.RaycastAll(origin, direction, distance, Physics.DefaultRaycastLayers,
                QueryTriggerInteraction.Ignore);
            ArenaPlayer victim = null;
            foreach (RaycastHit hit in hits) {
                ArenaPlayer candidate = hit.collider.GetComponentInParent<ArenaPlayer>();
                if (candidate == this || hit.distance >= distance) continue;
                distance = hit.distance;
                victim = candidate;
            }
            Vector3 end = origin + direction * distance;
            Vector3 start = muzzle != null && (muzzle.position - origin).sqrMagnitude < 9f
                ? muzzle.position : origin + direction * 0.6f;
            shotsFired++;
            lastHitNetId = 0;
            if (victim != null && !victim.dead) {
                int dealt = victim.TakeDamage(this);
                if (dealt > 0) {
                    hitsDealt++;
                    damageDealt += dealt;
                    lastHitNetId = victim.netId;
                }
            }
            LastShotStart = start;
            LastShotEnd = end;
            RpcShowShot(start, end);
        }

        [Server]
        private int TakeDamage(ArenaPlayer attacker) {
            if (dead) return 0;
            int applied = Mathf.Min(ShotDamage, health);
            health -= applied;
            if (health <= 0) Die(attacker);
            return applied;
        }

        [Server]
        private void Die(ArenaPlayer attacker) {
            if (dead) return;
            health = 0;
            dead = true;
            deaths++;
            if (attacker != null && attacker != this) attacker.kills++;
            respawnAt = NetworkTime.time + Mathf.Clamp(respawnDelay, 0.5f, 10f);
            ClearServerInput();
            controller.enabled = false;
        }

        [Server]
        private void Respawn() {
            controller.enabled = false;
            ApplyRespawnPose(spawnPosition, spawnRotation);
            verticalVelocity = -2f;
            requestedYaw = spawnRotation.eulerAngles.y;
            requestedPitch = serverPitch = 0f;
            lastServerInput = double.NegativeInfinity;
            ClearServerInput();
            nextShot = NetworkTime.time;
            health = MaximumHealth;
            dead = false;
            respawnAt = 0;
            respawnCount++;
            controller.enabled = true;
            RpcRespawnPose(spawnPosition, spawnRotation);
        }

        private void ApplyRespawnPose(Vector3 position, Quaternion rotation) {
            transform.SetPositionAndRotation(position, rotation);
            if (transformSync != null) {
                // Mirror 96 Reliable.ResetState also resets compression baselines. Preserve those
                // during a session; only discard interpolation across this reliable teleport RPC.
                transformSync.serverSnapshots.Clear();
                transformSync.clientSnapshots.Clear();
            }
            Physics.SyncTransforms();
        }

        private void OnDeadChanged(bool previous, bool current) {
            SetVisualsAlive(!current);
            if (isOwned && current) ClearTestInput();
        }

        private void SetVisualsAlive(bool alive) {
            if (presentationRenderers == null) return;
            foreach (Renderer item in presentationRenderers)
                if (item != null) item.enabled = alive;
        }

        [ClientRpc]
        private void RpcRespawnPose(Vector3 position, Quaternion rotation) {
            if (!isServer) ApplyRespawnPose(position, rotation);
            if (!isOwned) return;
            localYaw = rotation.eulerAngles.y;
            localPitch = 0f;
            ClearTestInput();
            nextInputSend = 0;
        }

        [ClientRpc]
        private void RpcShowShot(Vector3 start, Vector3 end) {
            LastShotStart = start;
            LastShotEnd = end;
            if (ArenaTracer.Spawn(start, end, new Color(1f, 0.8f, 0.15f), 0.12f, tracerMaterial) != null)
                TracersObserved++;
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private static bool Finite(Vector2 value) => Finite(value.x) && Finite(value.y);
    }
}
