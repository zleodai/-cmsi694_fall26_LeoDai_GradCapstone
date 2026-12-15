using UnityEngine;
using UnityEngine.Rendering;

namespace PlaytestOps.Arena {
    public sealed class ArenaTracer : MonoBehaviour {
        public static int CreatedCount { get; private set; }
        public static int ActiveCount { get; private set; }

        public Vector3 StartPoint { get; private set; }
        public Vector3 EndPoint { get; private set; }
        public LineRenderer Line { get; private set; }

        private static int counterGeneration;
        private Material ownedMaterial;
        private float expiresAt;
        private int creationGeneration;
        private bool counted;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetCounters() {
            CreatedCount = 0;
            ActiveCount = 0;
            unchecked { counterGeneration++; }
        }

        public static ArenaTracer Spawn(Vector3 start, Vector3 end, Color color,
            float duration = 0.12f, Material material = null) {
            if (!IsFinite(start) || !IsFinite(end) ||
                !IsFinite(color.r) || !IsFinite(color.g) || !IsFinite(color.b) || !IsFinite(color.a)) {
                return null;
            }

            duration = Mathf.Clamp(IsFinite(duration) ? duration : 0.12f, 0.03f, 0.5f);

            Material fallbackMaterial = null;
            if (material == null) {
                Shader shader = Shader.Find("Universal Render Pipeline/Unlit") ??
                                Shader.Find("Unlit/Color") ?? Shader.Find("Sprites/Default");
                if (shader == null) return null;

                fallbackMaterial = new Material(shader) { name = "ArenaTracer (Runtime)" };
                if (fallbackMaterial.HasProperty("_BaseColor")) fallbackMaterial.SetColor("_BaseColor", color);
                if (fallbackMaterial.HasProperty("_Color")) fallbackMaterial.SetColor("_Color", color);
                material = fallbackMaterial;
            }

            var tracerObject = new GameObject("ArenaTracer");
            ArenaTracer tracer = tracerObject.AddComponent<ArenaTracer>();
            tracer.ownedMaterial = fallbackMaterial;
            tracer.StartPoint = start;
            tracer.EndPoint = end;
            tracer.expiresAt = Time.unscaledTime + duration;

            LineRenderer line = tracerObject.AddComponent<LineRenderer>();
            tracer.Line = line;
            line.useWorldSpace = true;
            line.positionCount = 2;
            line.SetPosition(0, start);
            line.SetPosition(1, end);
            line.startWidth = 0.035f;
            line.endWidth = 0.035f;
            // Fallback materials already carry the tint; avoid applying it twice.
            Color vertexColor = fallbackMaterial != null ? Color.white : color;
            line.startColor = vertexColor;
            line.endColor = vertexColor;
            line.sharedMaterial = material;
            line.shadowCastingMode = ShadowCastingMode.Off;
            line.receiveShadows = false;

            tracer.creationGeneration = counterGeneration;
            tracer.counted = true;
            CreatedCount++;
            ActiveCount++;
            return tracer;
        }

        private void Update() {
            if (Time.unscaledTime >= expiresAt) Destroy(gameObject);
        }

        private void OnDestroy() {
            if (counted && creationGeneration == counterGeneration) {
                ActiveCount = Mathf.Max(0, ActiveCount - 1);
            }

            counted = false;
            if (ownedMaterial != null) Destroy(ownedMaterial);
        }

        private static bool IsFinite(Vector3 value) =>
            IsFinite(value.x) && IsFinite(value.y) && IsFinite(value.z);

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
