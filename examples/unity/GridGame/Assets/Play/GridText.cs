#nullable enable
using AiNative.GridGame;
using AiNative.Save;
using AiNative.Unity.Localization;

namespace AiNative.Examples.GridGame.Play
{
    internal static class GridText
    {
        internal static string SaveError(SaveStatus status, bool en) => status switch
        {
            SaveStatus.NotFound => en ? "No save yet" : "暂无存档",
            SaveStatus.Incompatible => en ? "Incompatible save" : "存档不兼容",
            SaveStatus.InsufficientSpace => en ? "Storage full" : "空间不足",
            SaveStatus.Busy => en ? "Wait for turn" : "请等待回合结束",
            SaveStatus.Corrupt or SaveStatus.Invalid => en ? "Invalid save" : "存档损坏",
            SaveStatus.OutcomeUnknown => en ? "Check save" : "存档待确认",
            SaveStatus.Conflict => en ? "Save changed" : "存档已变化",
            _ => en ? "Save unavailable" : "存档暂不可用"
        };

        internal static string Turn(GameLanguage language, GridGameView view) => view.Winner.HasValue ?
            TextKeys.Winner(language, view.Winner) : TextKeys.Turn(language, view.ActiveSide, view.TurnIndex);

        internal static string Status(GameLanguage language, string? value) => language[value switch
        {
            "WaitingForPlayers" => TextKeys.WaitingForPlayers,
            "Running" => TextKeys.Running,
            "WaitingForReconnect" => TextKeys.WaitingForReconnect,
            "Finished" => TextKeys.Finished,
            "Closed" => TextKeys.Closed,
            "Faulted" => TextKeys.Faulted,
            _ => TextKeys.Syncing
        }];

        internal static string EndReason(GameLanguage language, string code) => language[code switch
        {
            "PlayerLeft" => TextKeys.PlayerLeft,
            "GameWon" => TextKeys.GameWon,
            "IdleTimeout" => TextKeys.IdleTimeout,
            "ReconnectTimeout" => TextKeys.ReconnectTimeout,
            "SimulationFaulted" => TextKeys.SimulationFaulted,
            _ => TextKeys.Ended
        }];

        internal static string Feedback(GameLanguage language, string? code)
        {
            if (string.IsNullOrEmpty(code)) { return ""; }
            string? key = code switch
            {
                TextKeys.SelectUnit or TextKeys.SelectTarget or TextKeys.InvalidEndpoint or
                    TextKeys.InvalidCode or TextKeys.ReconnectFirst => code,
                "ConnectFailed" or "TransportError" => TextKeys.ConnectFailed,
                "RoomNotFound" or "RoomLost" => TextKeys.RoomNotFound,
                "RoomFull" => TextKeys.RoomFull,
                "InvalidResumeToken" or "SessionExpired" => TextKeys.SessionExpired,
                "NotYourTurn" or "WrongSide" => TextKeys.NotYourTurn,
                "Busy" => TextKeys.Busy,
                "ResponseTimeout" or "Timeout" => TextKeys.Timeout,
                "NoActionPoints" => TextKeys.NoActionPoints,
                "Blocked" => TextKeys.Blocked,
                "Occupied" => TextKeys.Occupied,
                "NotAdjacent" => TextKeys.NotAdjacent,
                "OutOfBounds" => TextKeys.OutOfBounds,
                "GameFinished" => TextKeys.GameFinished,
                "FriendlyTarget" => TextKeys.FriendlyTarget,
                "NotYourUnit" => TextKeys.NotYourUnit,
                "UnknownTarget" or "UnknownUnit" => TextKeys.UnknownUnit,
                "StaleTick" => TextKeys.StaleTick,
                "RemoteClose" or "SendFailed" => TextKeys.RemoteClose,
                "ControlUnavailable" or "ServiceUnavailable" => TextKeys.ServiceUnavailable,
                _ => null
            };
            return key == null ? TextKeys.UnknownError(language, code) : language[key];
        }
    }
}
