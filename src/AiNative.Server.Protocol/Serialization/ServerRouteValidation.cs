using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Wire;

namespace AiNative.Server.Protocol.Serialization;

public static class ServerRouteValidation
{
    /// <summary>用房间当前持有的路由核对请求，拒绝发往旧房间实例的消息。</summary>
    public static ServerMessageError CheckRoom(ServerMessage message, RoomRoute currentRoom)
        => message.Room == null ? ServerMessageError.InvalidMessage :
            message.Room == currentRoom ? ServerMessageError.None : ServerMessageError.StaleRoute;

    /// <summary>在房间路由校验之上，核对当前玩家及连接代次。房间在执行业务前调用。</summary>
    public static ServerMessageError CheckPlayer(ServerMessage message, RoomRoute currentRoom, PlayerBinding binding)
    {
        var error = CheckRoom(message, currentRoom);
        if (error != ServerMessageError.None)
        { return error; }
        if (message.Envelope.PlayerField == null || message.Connection == null)
        { return ServerMessageError.InvalidMessage; }
        if (ServerUuid.Read(message.Envelope.PlayerField) != binding.PlayerId)
        { return ServerMessageError.Unauthorized; }
        return message.Connection == binding.Connection ? ServerMessageError.None : ServerMessageError.StaleRoute;
    }

    internal static bool MatchesEnvelope(ServerEnvelope envelope, ServerReceiveContext context)
    {
        if (envelope.RoomField is { } route)
        {
            var worker = context.Local.Role == ServerRole.Game ? context.Local : context.Remote.Role == ServerRole.Game ? context.Remote : null;
            if (ServerUuid.Read(route.ControlEpoch) != context.ControlEpoch ||
                worker != null && (route.WorkerId != worker.ServiceId || ServerUuid.Read(route.WorkerBootId) != worker.BootId))
            { return false; }
        }
        if (envelope.ConnectionField is { } connection)
        {
            var gateway = context.Local.Role == ServerRole.Gateway ? context.Local : context.Remote.Role == ServerRole.Gateway ? context.Remote : null;
            if (gateway != null && (connection.GatewayId != gateway.ServiceId || ServerUuid.Read(connection.GatewayBootId) != gateway.BootId))
            { return false; }
        }
        var match = envelope.AuthenticateResult?.ActiveMatch ?? envelope.ReserveMembership?.Intent?.Join;
        return match == null || ServerUuid.Read(match.ControlEpoch) == context.ControlEpoch;
    }
}
