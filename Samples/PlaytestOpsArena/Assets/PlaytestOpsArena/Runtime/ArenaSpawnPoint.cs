using UnityEngine;

namespace PlaytestOps.Arena
{
    /// <summary>Stable lobby slot placement, independent of Unity's callback ordering.</summary>
    public sealed class ArenaSpawnPoint : MonoBehaviour
    {
        [Min(0)] public int slot;
    }
}
