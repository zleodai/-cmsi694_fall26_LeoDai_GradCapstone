using System;
using System.IO;
using System.Linq;
using Mirror;
using kcp2k;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace PlaytestOps.Arena.Editor
{
    public static class ArenaBuilder
    {
        public const string Root = "Assets/PlaytestOpsArena";
        public const string Lobby = Root + "/Scenes/ArenaLobby.unity";
        public const string Game = Root + "/Scenes/ArenaGame.unity";

        [MenuItem("Tools/PlaytestOps Arena/Open lobby")]
        public static void OpenLobby()
        {
            if (EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                EditorSceneManager.OpenScene(Lobby);
        }

        [MenuItem("Tools/PlaytestOps Arena/Build Windows playtest")]
        public static void BuildWindows()
        {
            string output = Path.GetFullPath("Builds/PlaytestOpsArena/" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "/PlaytestOpsArena.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(output));
            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = new[] { Lobby, Game }, locationPathName = output,
                target = BuildTarget.StandaloneWindows64, options = BuildOptions.None
            });
            if (report.summary.result != UnityEditor.Build.Reporting.BuildResult.Succeeded)
                throw new Exception("Arena Windows build failed: " + report.summary.result);
            Debug.Log("[Arena] Windows playtest built: " + output);
        }

        [MenuItem("Tools/PlaytestOps Arena/Rebuild fixture scenes and prefabs")]
        public static void Create()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
                throw new InvalidOperationException("Stop Play Mode before rebuilding the fixture.");
            for (int i = 0; i < SceneManager.sceneCount; i++)
                if (SceneManager.GetSceneAt(i).isDirty)
                    throw new InvalidOperationException("Save your open scenes before rebuilding the fixture.");

            foreach (string folder in new[] { "Scenes", "Prefabs", "Materials" })
                Directory.CreateDirectory(Root + "/" + folder);
            AssetDatabase.Refresh();
            Material floor = Mat("Floor", new Color(.12f, .17f, .22f));
            Material wall = Mat("Wall", new Color(.27f, .35f, .42f));
            Material cover = Mat("Cover", new Color(.45f, .53f, .57f));
            Material blue = Mat("Blue", new Color(.09f, .65f, .95f));
            Material orange = Mat("Orange", new Color(1f, .43f, .14f));
            Material gun = Mat("Gun", new Color(.08f, .1f, .14f));
            Material white = Mat("White", new Color(.85f, .92f, .96f));
            string tracerPath = Root + "/Materials/Tracer.mat";
            var tracerMaterial = AssetDatabase.LoadAssetAtPath<Material>(tracerPath);
            if (tracerMaterial == null)
            {
                tracerMaterial = new Material(Shader.Find("Universal Render Pipeline/Unlit"));
                tracerMaterial.color = new Color(1f, .85f, .25f);
                AssetDatabase.CreateAsset(tracerMaterial, tracerPath);
            }

            // A transient empty scene keeps generated prefab objects out of the user's scene.
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var player = new GameObject("ArenaPlayer");
            player.AddComponent<NetworkIdentity>();
            var cc = player.AddComponent<CharacterController>();
            cc.height = 1.8f; cc.radius = .35f; cc.center = new Vector3(0, .9f, 0);
            cc.stepOffset = .28f; cc.slopeLimit = 50; cc.skinWidth = .035f;
            var networkTransform = player.AddComponent<NetworkTransformReliable>();
            networkTransform.syncDirection = SyncDirection.ServerToClient;
            networkTransform.syncScale = false;
            var controller = player.AddComponent<ArenaPlayer>();
            var body = Primitive("Body", PrimitiveType.Capsule, new Vector3(0, .9f, 0), new Vector3(.7f, .9f, .7f), blue, player.transform, false);
            var visor = Primitive("Visor", PrimitiveType.Cube, new Vector3(0, 1.5f, .31f), new Vector3(.48f, .16f, .12f), gun, player.transform, false);
            var view = new GameObject("View").transform;
            view.SetParent(player.transform, false); view.localPosition = new Vector3(0, 1.55f, 0);
            var cameraObject = new GameObject("PlayerCamera", typeof(Camera), typeof(AudioListener));
            cameraObject.transform.SetParent(view, false); cameraObject.tag = "MainCamera";
            var camera = cameraObject.GetComponent<Camera>(); camera.fieldOfView = 75; camera.nearClipPlane = .06f;
            camera.enabled = false; cameraObject.GetComponent<AudioListener>().enabled = false;
            var weapon = Primitive("Raycast rifle", PrimitiveType.Cube, new Vector3(.3f, -.25f, .65f), new Vector3(.14f, .16f, .85f), gun, view, false);
            Primitive("Barrel band", PrimitiveType.Cube, new Vector3(.3f, -.25f, 1.04f), new Vector3(.16f, .18f, .08f), orange, view, false);
            var muzzle = new GameObject("Muzzle").transform;
            muzzle.SetParent(view, false); muzzle.localPosition = new Vector3(.3f, -.25f, 1.12f);
            controller.viewPivot = view; controller.playerCamera = camera;
            controller.muzzle = muzzle; controller.bodyRenderer = body.GetComponent<Renderer>();
            var playerSerialized = new SerializedObject(controller);
            playerSerialized.FindProperty("tracerMaterial").objectReferenceValue = tracerMaterial;
            playerSerialized.ApplyModifiedPropertiesWithoutUndo();
            GameObject playerPrefab = PrefabUtility.SaveAsPrefabAsset(player, Root + "/Prefabs/ArenaPlayer.prefab");
            UnityEngine.Object.DestroyImmediate(player);

            var room = new GameObject("ArenaRoomPlayer", typeof(NetworkIdentity), typeof(ArenaRoomPlayer));
            room.GetComponent<ArenaRoomPlayer>().showRoomGUI = false;
            GameObject roomPrefab = PrefabUtility.SaveAsPrefabAsset(room, Root + "/Prefabs/ArenaRoomPlayer.prefab");
            UnityEngine.Object.DestroyImmediate(room);

            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Environment(floor, wall, cover, blue, orange, white);
            for (int i = 0; i < 4; i++)
            {
                var spawn = new GameObject("Spawn " + (i + 1), typeof(NetworkStartPosition), typeof(ArenaSpawnPoint));
                spawn.GetComponent<ArenaSpawnPoint>().slot = i;
                spawn.transform.position = new Vector3(i % 2 == 0 ? -7 : 7, .15f, i < 2 ? 0 : 7);
                spawn.transform.rotation = Quaternion.Euler(0, i % 2 == 0 ? 90 : -90, 0);
            }
            Overview();
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Game);

            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Environment(floor, wall, cover, blue, orange, white);
            Overview();
            var managerObject = new GameObject("PlaytestOps Arena Network", typeof(KcpTransport), typeof(ArenaRoomManager), typeof(ArenaLobbyUI));
            var transport = managerObject.GetComponent<KcpTransport>(); transport.Port = 7777;
            var manager = managerObject.GetComponent<ArenaRoomManager>();
            manager.transport = transport; manager.networkAddress = "localhost"; manager.maxConnections = 4;
            manager.minPlayers = 2; manager.showRoomGUI = false; manager.autoCreatePlayer = true;
            manager.RoomScene = Lobby; manager.GameplayScene = Game; manager.offlineScene = Lobby;
            manager.playerPrefab = playerPrefab; manager.roomPlayerPrefab = roomPrefab.GetComponent<ArenaRoomPlayer>();
            manager.playerSpawnMethod = PlayerSpawnMethod.RoundRobin;
            manager.sendRate = 30;
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Lobby);

            var existing = EditorBuildSettings.scenes.Where(s => s.path != Lobby && s.path != Game).ToList();
            existing.Insert(0, new EditorBuildSettingsScene(Game, true));
            existing.Insert(0, new EditorBuildSettingsScene(Lobby, true));
            EditorBuildSettings.scenes = existing.ToArray();
            PlayerSettings.runInBackground = true;
            AssetDatabase.SaveAssets();
            Selection.activeGameObject = managerObject;
            Debug.Log("[Arena] Created Lobby, Game, room/game prefabs. Mirror KCP localhost:7777; 2-4 players. Existing scenes retained.");
        }

        public static object Validate()
        {
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(Root + "/Prefabs/ArenaPlayer.prefab");
            if (prefab == null || prefab.GetComponent<ArenaPlayer>() == null || prefab.GetComponent<CharacterController>() == null)
                throw new Exception("Missing gameplay prefab components.");
            if (prefab.GetComponent<NetworkTransformReliable>().syncDirection != SyncDirection.ServerToClient)
                throw new Exception("Gameplay transform must be server-authoritative.");
            if (!EditorBuildSettings.scenes.Any(s => s.path == Lobby && s.enabled) || !EditorBuildSettings.scenes.Any(s => s.path == Game && s.enabled))
                throw new Exception("Fixture scenes missing from build list.");
            var manager = UnityEngine.Object.FindAnyObjectByType<ArenaRoomManager>();
            if (manager == null || manager.transport is not KcpTransport || manager.minPlayers != 2 || manager.playerPrefab != prefab || manager.roomPlayerPrefab == null)
                throw new Exception("Lobby manager wiring invalid.");
            return new { valid = true, playerPrefab = AssetDatabase.GetAssetPath(prefab), lobby = Lobby, game = Game, transport = "KCP", port = 7777, scenes = EditorBuildSettings.scenes.Select(s => s.path).ToArray() };
        }

        static Material Mat(string name, Color color)
        {
            string path = Root + "/Materials/" + name + ".mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat == null)
            {
                mat = new Material(Shader.Find("Universal Render Pipeline/Lit"));
                AssetDatabase.CreateAsset(mat, path);
            }
            mat.color = color; mat.SetFloat("_Smoothness", .22f); EditorUtility.SetDirty(mat); return mat;
        }

        static GameObject Primitive(string name, PrimitiveType type, Vector3 position, Vector3 scale, Material mat, Transform parent = null, bool collider = true)
        {
            var go = GameObject.CreatePrimitive(type); go.name = name;
            if (parent != null) go.transform.SetParent(parent, false);
            go.transform.localPosition = position; go.transform.localScale = scale;
            go.GetComponent<Renderer>().sharedMaterial = mat;
            if (!collider) UnityEngine.Object.DestroyImmediate(go.GetComponent<Collider>());
            return go;
        }

        static void Environment(Material floor, Material wall, Material cover, Material blue, Material orange, Material white)
        {
            RenderSettings.ambientMode = AmbientMode.Flat; RenderSettings.ambientLight = new Color(.6f, .65f, .72f);
            RenderSettings.fog = true; RenderSettings.fogColor = new Color(.055f, .08f, .12f); RenderSettings.fogMode = FogMode.Linear;
            RenderSettings.fogStartDistance = 35; RenderSettings.fogEndDistance = 80;
            var sun = new GameObject("Arena light", typeof(Light));
            var light = sun.GetComponent<Light>(); light.type = LightType.Directional; light.intensity = 1.7f;
            light.shadows = LightShadows.Soft; sun.transform.rotation = Quaternion.Euler(50, -35, 0);
            Primitive("Arena floor", PrimitiveType.Cube, new Vector3(0, -.25f, 0), new Vector3(24, .5f, 24), floor);
            Primitive("North wall", PrimitiveType.Cube, new Vector3(0, 2, 12), new Vector3(25, 4, .5f), wall);
            Primitive("South wall", PrimitiveType.Cube, new Vector3(0, 2, -12), new Vector3(25, 4, .5f), wall);
            Primitive("West wall", PrimitiveType.Cube, new Vector3(-12, 2, 0), new Vector3(.5f, 4, 24), wall);
            Primitive("East wall", PrimitiveType.Cube, new Vector3(12, 2, 0), new Vector3(.5f, 4, 24), wall);
            Primitive("Blue spawn stripe", PrimitiveType.Cube, new Vector3(-10, .015f, 0), new Vector3(.15f, .03f, 22), blue, null, false);
            Primitive("Orange spawn stripe", PrimitiveType.Cube, new Vector3(10, .015f, 0), new Vector3(.15f, .03f, 22), orange, null, false);
            // Leave the center firing lane clear for two-player combat checks.
            foreach (var p in new[] { new Vector3(-4, .75f, -5), new Vector3(4, .75f, 5), new Vector3(0, .75f, -8), new Vector3(0, .75f, 8) })
                Primitive("Cover block", PrimitiveType.Cube, p, new Vector3(3, 1.5f, 2), cover);
            for (int i = -10; i <= 10; i += 2)
            {
                Primitive("Floor marking", PrimitiveType.Cube, new Vector3(i, .008f, 0), new Vector3(.025f, .016f, 23), wall, null, false);
                Primitive("Floor marking", PrimitiveType.Cube, new Vector3(0, .009f, i), new Vector3(23, .018f, .025f), wall, null, false);
            }
        }

        static void Overview()
        {
            var go = new GameObject("Arena overview", typeof(Camera), typeof(AudioListener), typeof(ArenaSceneCamera));
            go.transform.position = new Vector3(-11, 12, -14); go.transform.LookAt(new Vector3(0, .5f, 0));
            var camera = go.GetComponent<Camera>(); camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(.035f, .055f, .085f); camera.fieldOfView = 65;
        }
    }
}
