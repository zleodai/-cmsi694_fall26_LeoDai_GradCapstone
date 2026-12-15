using System;
using System.Text;
using Mirror;
using UnityEngine;

namespace PlaytestOps.Arena
{
    public sealed class ArenaRoomPlayer : NetworkRoomPlayer
    {
        [SyncVar] string playerName = "Player";
        public string PlayerName => playerName;
        public bool IsHostPlayer => index == 0;

        public override void OnStartLocalPlayer()
        {
            base.OnStartLocalPlayer();
            if (NetworkManager.singleton is ArenaRoomManager manager)
                manager.PublishLocalPlayerName(this);
        }

        [Command]
        public void CmdSetPlayerName(string value)
        {
            // The connection can name only the lobby object it owns.
            if (NetworkManager.singleton is not ArenaRoomManager manager || !manager.IsRoomScene) return;
            SetServerDisplayName(value);
        }

        [Server]
        public void SetServerDisplayName(string value)
        {
            playerName = NormalizeDisplayName(value, "Player");
        }

        public static string NormalizeDisplayName(string value, string fallback)
        {
            if (string.IsNullOrWhiteSpace(value)) return fallback;
            var text = new StringBuilder();
            foreach (char character in value.Trim())
            {
                if (!char.IsControl(character) && character != '<' && character != '>') text.Append(character);
                if (text.Length == 24) break;
            }
            return text.Length == 0 ? fallback : text.ToString();
        }
    }
}
