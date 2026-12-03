using AiNative.UnityCore.UI;
using UnityEngine;
using UnityEngine.UI;

namespace GameRooms
{
    public sealed class RoomMenu : UIView
    {
        public GameObject menu, lobby, toolbar;
        public Button single, online, connect, back, create, join, copy, start, leave, exitGame, disconnect;
        public Text status, room, playStatus;
        public InputField host, port, code;
    }
}
