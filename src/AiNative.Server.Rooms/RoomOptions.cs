using System;
using System.Text.Json;
using AiNative.Hosting;

namespace AiNative.Server.Rooms;

public sealed record RoomOptions(int MinPlayers = 2, int MaxPlayers = 2, string StartMode = "full",
    bool ContinueOnDisconnect = false, bool ContinueOnLeave = false, int ReconnectSeconds = 120)
{
    public static RoomOptions Parse(JsonElement json)
    {
        foreach (var field in json.EnumerateObject())
        {
            if (field.Name is not ("minPlayers" or "maxPlayers" or "startMode" or "continueOnDisconnect" or "continueOnLeave" or "reconnectSeconds"))
            { throw new ArgumentException("未知房间配置字段 " + field.Name); }
        }
        var options = new RoomOptions(
            json.TryGetProperty("minPlayers", out var min) ? min.GetInt32() : 2,
            json.TryGetProperty("maxPlayers", out var max) ? max.GetInt32() : 2,
            json.TryGetProperty("startMode", out var mode) ? mode.GetString()! : "full",
            json.TryGetProperty("continueOnDisconnect", out var disconnect) && disconnect.GetBoolean(),
            json.TryGetProperty("continueOnLeave", out var leave) && leave.GetBoolean(),
            json.TryGetProperty("reconnectSeconds", out var seconds) ? seconds.GetInt32() : 120);
        return options.Validate();
    }

    internal RoomOptions Validate()
    {
        if (MaxPlayers is < 1 or > 8 || MinPlayers < 1 || MinPlayers > MaxPlayers ||
            StartMode is not ("host" or "full") || ReconnectSeconds is < 1 or > 86400)
        { throw new ArgumentException("房间人数须在 1 到 8 之间，开局方式为 full 或 host，重连期限为 1 到 86400 秒。"); }
        return this;
    }
}
