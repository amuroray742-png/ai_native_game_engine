#nullable enable
using Core = AiNative.UnityCore.Core;

namespace GameClient
{
    public static partial class GameApplication
    {
        static partial void ConfigureRooms(Core core, ref UnityEngine.GameObject? roomRoot)
        {
            var rooms = GameRooms.RoomApplication.Configure(core);
            roomRoot = rooms.gameObject;
            _openMenu = rooms.Open;
        }
    }
}
