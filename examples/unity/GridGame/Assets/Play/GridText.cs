namespace AiNative.Examples.GridGame.Play
{
    internal static class GridText
    {
        internal static string Status(string value) => value switch
        {
            "WaitingForPlayers" => "等待另一位玩家", "Running" => "对局中", "WaitingForReconnect" => "等待玩家重连",
            "Finished" => "对局结束", "Closed" => "房间已关闭", "Faulted" => "房间异常", _ => "同步房间中"
        };

        internal static string EndReason(string code) => code switch
        {
            "PlayerLeft" => "玩家已离开", "GameWon" => "胜负已定", "IdleTimeout" => "房间空闲超时",
            "ReconnectTimeout" => "重连超时", "SimulationFaulted" => "对局发生错误", _ => "对局已结束"
        };

        internal static string Error(string value) => value switch
        {
            null or "" => "", "ConnectFailed" or "TransportError" => "连接失败，请检查服务器地址和端口。",
            "RoomNotFound" or "RoomLost" => "房间不存在或已关闭。", "RoomFull" => "房间已满。",
            "InvalidResumeToken" or "SessionExpired" => "身份已过期，请重新连接。",
            "NotYourTurn" or "WrongSide" => "请等待对方结束回合。", "Busy" => "正在处理，请稍候。",
            "ResponseTimeout" or "Timeout" => "请求超时，请重试。", "NoActionPoints" => "行动点不足。",
            "Blocked" => "这个格子有障碍物。", "Occupied" => "这个格子已有棋子。", "NotAdjacent" => "只能攻击相邻的敌方棋子。",
            "OutOfBounds" => "目标在棋盘外。", "GameFinished" => "本局已结束。", "FriendlyTarget" => "不能攻击己方棋子。",
            "NotYourUnit" => "请选择己方棋子。", "UnknownTarget" or "UnknownUnit" => "目标棋子不存在。",
            "StaleTick" => "正在同步最新棋盘。", "RemoteClose" or "SendFailed" => "连接已断开，请重新连接。",
            "ControlUnavailable" or "ServiceUnavailable" => "服务暂时不可用。",
            _ => "操作未完成（" + value + "）"
        };
    }
}
