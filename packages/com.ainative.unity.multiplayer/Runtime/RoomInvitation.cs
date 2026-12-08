#nullable enable
using System;

namespace AiNative.Unity.Multiplayer
{
    /// <summary>玩家复制的房间码。传入游戏 ID 时，房间码只能用于该游戏；旧两段格式传 null。</summary>
    public static class RoomInvitation
    {
        public static string Format(string? gameId, string epoch, string roomId) =>
            gameId == null ? $"{epoch}/{roomId}" : $"{gameId}/{epoch}/{roomId}";

        public static bool TryParse(string text, string? gameId, out string epoch, out string roomId)
        {
            epoch = roomId = string.Empty;
            var parts = text.Trim().Split('/');
            int start = gameId == null ? 0 : 1;
            if (parts.Length != start + 2 || (gameId != null && parts[0] != gameId)) { return false; }
            if (!Guid.TryParseExact(parts[start], "D", out Guid parsedEpoch) ||
                !Guid.TryParseExact(parts[start + 1], "D", out Guid parsedRoom)) { return false; }

            epoch = parsedEpoch.ToString("D");
            roomId = parsedRoom.ToString("D");
            return true;
        }
    }
}
