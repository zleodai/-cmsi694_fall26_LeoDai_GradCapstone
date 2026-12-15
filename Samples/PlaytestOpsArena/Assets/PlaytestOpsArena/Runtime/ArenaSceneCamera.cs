using Mirror;
using UnityEngine;

namespace PlaytestOps.Arena
{
    /// <summary>Overview until a local gameplay avatar owns the view.</summary>
    [RequireComponent(typeof(Camera))]
    public sealed class ArenaSceneCamera : MonoBehaviour
    {
        Camera overview;
        AudioListener listener;

        void Awake()
        {
            overview = GetComponent<Camera>();
            listener = GetComponent<AudioListener>();
            Application.runInBackground = true;
            // Keep several local game windows responsive without unbounded background rendering.
            Application.targetFrameRate = 60;
            QualitySettings.vSyncCount = 0;
        }

        void LateUpdate()
        {
            bool useOverview = NetworkClient.localPlayer == null ||
                               NetworkClient.localPlayer.GetComponent<ArenaPlayer>() == null;
            overview.enabled = useOverview;
            if (listener != null) listener.enabled = useOverview;
        }
    }
}
