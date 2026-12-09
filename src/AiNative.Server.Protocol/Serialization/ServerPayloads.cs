using System;
using System.Collections.Generic;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Wire;
using Google.Protobuf;
using Body = AiNative.Server.Protocol.Wire.ServerEnvelope.BodyOneofCase;

namespace AiNative.Server.Protocol.Serialization;

internal static class ServerPayloads
{
    internal static bool IsAllowed(Body type, ServerRole source, ServerRole target)
    {
        return type switch
        {
            Body.LinkPing or Body.LinkPong => source != target && System.Enum.IsDefined(source) && System.Enum.IsDefined(target),
            Body.AbandonMembership => source == ServerRole.Gateway && target == ServerRole.Lobby,
            Body.AbandonSeat or Body.MembershipLeftAck => source == ServerRole.Lobby && target == ServerRole.Game,
            Body.SeatAbandoned or Body.MembershipLeft => source == ServerRole.Game && target == ServerRole.Lobby,
            Body.WorkerInventoryPage or Body.ReconcileWorker or Body.WorkerResumed or Body.RegisterWorker or Body.CapacityReport or Body.ControlHeartbeat or Body.RoomClosed => source == ServerRole.Game && target == ServerRole.Lobby,
            Body.AllocateRoom or Body.QueryAllocation or Body.AdmitPlayer or Body.QueryMembership => source == ServerRole.Lobby && target == ServerRole.Game,
            Body.WorkerInventoryPageResult or Body.WorkerResumeResult or Body.ReconcileWorkerResult or Body.RegisterWorkerResult or Body.ControlHeartbeatResult => source == ServerRole.Lobby && target == ServerRole.Game,
            Body.AuthenticateResult or Body.SessionReplaced or Body.PrepareBindingResult => source == ServerRole.Auth && target == ServerRole.Gateway,
            Body.ResolveMembershipResult => source == ServerRole.Lobby && (target == ServerRole.Auth || target == ServerRole.Gateway),
            Body.ReserveMembershipResult or Body.GatewayReadyResult => source == ServerRole.Lobby && target == ServerRole.Gateway,
            Body.WorkerClosed => source == ServerRole.Lobby && (target == ServerRole.Auth || target == ServerRole.Gateway),
            Body.AllocationResult or Body.MembershipResult => source == ServerRole.Game && target == ServerRole.Lobby,
            Body.Authenticate or Body.PrepareBinding => source == ServerRole.Gateway && target == ServerRole.Auth,
            Body.ResolveMembership => (source == ServerRole.Auth || source == ServerRole.Gateway) && target == ServerRole.Lobby,
            Body.ExpireIdleIdentity or Body.ClaimSession => source == ServerRole.Auth && target == ServerRole.Lobby,
            Body.ExpireIdleIdentityResult => source == ServerRole.Lobby && target == ServerRole.Auth,
            Body.ReserveMembership or Body.GatewayReadyQuery => source == ServerRole.Gateway && target == ServerRole.Lobby,
            Body.BindPlayer => source == ServerRole.Auth && target == ServerRole.Game,
            Body.BindingResult => source == ServerRole.Game && target == ServerRole.Auth,
            Body.RelayCommand or Body.RoomRequest or Body.GatewayRouteLost => source == ServerRole.Gateway && target == ServerRole.Game,
            Body.RoomEnvelope => source == ServerRole.Game && target == ServerRole.Gateway,
            _ => false
        };
    }

    internal static bool Validate(ServerEnvelope envelope) => envelope switch
    {
        { LinkPing: { } p } => p.HasNonce && p.Nonce >= 0,
        { LinkPong: { } p } => p.HasNonce && p.Nonce >= 0,
        { RegisterWorker: { } p } => Text(p.GameId) && Text(p.GameVersion) && Digest(p.ConfigurationDigest) &&
            p.HasMaxRoomThreads && p.MaxRoomThreads > 0,
        { RegisterWorkerResult: { } p } => Code(p.Code),
        { WorkerInventoryPage: { } p } => p.HasOffset && p.Offset >= 0 && ValidInventory(p.Rooms) && p.HasDraining,
        { ReconcileWorker: { } p } => p.HasOffset && p.Offset >= 0 && ValidInventory(p.Rooms) && p.HasDraining,
        { WorkerInventoryPageResult: { } p } => p.HasNextOffset && p.NextOffset > 0,
        { WorkerResumed: { } p } => Uuid(p.ReconciliationId),
        { WorkerResumeResult: { } p } => Code(p.Code),
        { ReconcileWorkerResult: { } p } => Code(p.Code),
        { CapacityReport: { } p } => p.HasActiveThreads && p.ActiveThreads >= 0 && p.HasReservedThreads && p.ReservedThreads >= 0 && p.HasDraining,
        { ControlHeartbeat: { } p } => p.HasNonce && p.Nonce >= 0,
        { ControlHeartbeatResult: { } p } => p.HasNonce && p.Nonce >= 0,
        { AllocateRoom: { } p } => Uuid(p.AllocationId) && Uuid(p.RoomId) && Text(p.GameId) && Text(p.GameVersion) &&
            Digest(p.ConfigurationDigest),
        { QueryAllocation: { } p } => Uuid(p.AllocationId),
        { AllocationResult: { } p } => Uuid(p.AllocationId) && Code(p.Code) &&
            (p.RouteNull || (p.RouteValueCase == AllocationResultBody.RouteValueOneofCase.Route && ValidRoom(p.Route))) &&
            ((p.Code == "Ok") == (p.Route != null)),
        { GatewayReadyQuery: { } p } => p.HasNonce && p.Nonce >= 0,
        { GatewayReadyResult: { } p } => p.HasNonce && p.Nonce >= 0 && ValidWorkers(p.Workers),
        { ClaimSession: { } p } => Uuid(p.PlayerId) && ValidConnection(p.Connection) && p.Connection.ConnectionGeneration > 0,
        { SessionReplaced: { } p } => Uuid(p.PlayerId) && ValidConnection(p.Connection) && p.Connection.ConnectionGeneration > 0,
        { Authenticate: { } p } => ValidConnection(p.Connection) &&
            (p.ResumeTokenNull || (p.ResumeTokenValueCase == AuthenticateBody.ResumeTokenValueOneofCase.ResumeToken && Text(p.ResumeToken, 512))),
        { AuthenticateResult: { } p } => Code(p.Code) && ValidConnection(p.Connection) &&
            (p.PlayerIdNull || (p.PlayerIdValueCase == AuthenticateResultBody.PlayerIdValueOneofCase.PlayerId && Uuid(p.PlayerId))) &&
            (p.ResumeTokenNull || (p.ResumeTokenValueCase == AuthenticateResultBody.ResumeTokenValueOneofCase.ResumeToken && Text(p.ResumeToken, 512))) &&
            (p.ActiveMatchNull || (p.ActiveMatchValueCase == AuthenticateResultBody.ActiveMatchValueOneofCase.ActiveMatch && ValidMatch(p.ActiveMatch))) &&
            (p.RouteNull || (p.RouteValueCase == AuthenticateResultBody.RouteValueOneofCase.Route && ValidRoom(p.Route))) &&
            ValidAuthentication(p),
        { ResolveMembership: { } p } => Uuid(p.PlayerId),
        { ResolveMembershipResult: { } p } => Code(p.Code) && Uuid(p.PlayerId) &&
            (p.MembershipOperationIdNull || (p.MembershipOperationIdValueCase == ResolveMembershipResultBody.MembershipOperationIdValueOneofCase.MembershipOperationId && Uuid(p.MembershipOperationId))) &&
            (p.RouteNull || (p.RouteValueCase == ResolveMembershipResultBody.RouteValueOneofCase.Route && ValidRoom(p.Route))) &&
            (p.MembershipOperationIdNull == p.RouteNull),
        { ExpireIdleIdentity: { } p } => Uuid(p.PlayerId),
        { ExpireIdleIdentityResult: { } p } => Uuid(p.PlayerId) && p.Code is ("Ok" or "Busy" or "OperationConflict"),
        { ReserveMembership: { } p } => Uuid(p.MembershipOperationId) && Uuid(p.PlayerId) && ValidIntent(p.Intent) && ValidConnection(p.Connection) &&
            p.Connection.ConnectionGeneration > 0,
        { ReserveMembershipResult: { } p } => Code(p.Code) && Uuid(p.MembershipOperationId) && Uuid(p.PlayerId) &&
            (p.RouteNull || (p.RouteValueCase == ReserveMembershipResultBody.RouteValueOneofCase.Route && ValidRoom(p.Route))) &&
            ((p.Code == "Ok") == (p.Route != null)),
        { AbandonMembership: { } p } => Uuid(p.MembershipOperationId) && Uuid(p.PlayerId) && ValidConnection(p.Connection) &&
            p.Connection.ConnectionGeneration > 0,
        { AbandonSeat: { } p } => Uuid(p.MembershipOperationId) && Uuid(p.PlayerId) && ValidConnection(p.Connection) && ValidRoom(p.Route) &&
            p.Connection.ConnectionGeneration > 0,
        { SeatAbandoned: { } p } => Uuid(p.MembershipOperationId) && Uuid(p.PlayerId) && ValidConnection(p.Connection) && ValidRoom(p.Route) &&
            Code(p.Code) && p.Connection.ConnectionGeneration > 0,
        { MembershipLeft: { } p } => Uuid(p.MembershipOperationId) && Uuid(p.PlayerId) && ValidRoom(p.Route),
        { MembershipLeftAck: { } p } => Uuid(p.MembershipOperationId) && Uuid(p.PlayerId) && ValidRoom(p.Route),
        { AdmitPlayer: { } p } => Uuid(p.MembershipOperationId) && Uuid(p.PlayerId) && ValidRoom(p.Route),
        { QueryMembership: { } p } => Uuid(p.MembershipOperationId) && Uuid(p.PlayerId) && ValidRoom(p.Route),
        { MembershipResult: { } p } => Uuid(p.MembershipOperationId) && Uuid(p.PlayerId) && ValidRoom(p.Route) && Code(p.Code) &&
            (p.SeatNull || (p.SeatValueCase == MembershipResultBody.SeatValueOneofCase.Seat && p.Seat is >= 0 and < 8)) &&
            ((p.Code == "Ok") == !p.SeatNull),
        { PrepareBinding: { } p } => Uuid(p.PlayerId) && ValidRoom(p.Route) && ValidConnection(p.Connection),
        { BindPlayer: { } p } => Uuid(p.PlayerId) && ValidRoom(p.Route) && ValidConnection(p.Connection),
        { PrepareBindingResult: { } p } => Uuid(p.PlayerId) && ValidRoom(p.Route) && ValidConnection(p.Connection) && Code(p.Code),
        { BindingResult: { } p } => Uuid(p.PlayerId) && ValidRoom(p.Route) && ValidConnection(p.Connection) && Code(p.Code),
        { RelayCommand: { } p } => Uuid(p.PlayerId) && ValidRoom(p.Route) && ValidConnection(p.Connection) && RequestId(p.RequestId) &&
            p.HasRequestSequence && p.RequestSequence >= 0 && p.HasExpectedTick && p.ExpectedTick >= 0 && p.HasCommand,
        { RoomRequest: { } p } => Uuid(p.PlayerId) && ValidRoom(p.Route) && ValidConnection(p.Connection) && RequestId(p.RequestId) &&
            p.RequestType is ("ResumeRoom" or "GetRoom" or "LeaveRoom"),
        { RoomEnvelope: { } p } => ValidRoom(p.Route) && ValidConnection(p.Connection) && p.HasMessage && p.Message.Length > 0,
        { GatewayRouteLost: { } p } => ValidRoom(p.Route) && ValidConnection(p.Connection),
        { RoomClosed: { } p } => ValidRoom(p.Route) && Reason(p.Reason),
        { WorkerClosed: { } p } => Text(p.WorkerId) && Uuid(p.WorkerBootId) && Reason(p.Reason),
        _ => false
    };

    internal static bool Text(string? value, int max = 128) => value is { Length: > 0 } && value.Length <= max;
    internal static bool Uuid(ByteString value) => WireUuid.TryDecode(value, out _);
    private static bool RequestId(string value) => Text(value, 64) &&
        System.Linq.Enumerable.All(value, c => char.IsAsciiLetterOrDigit(c) || c == '-');
    private static bool Digest(string value) => value.Length == 64 &&
        System.Linq.Enumerable.All(value, c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');
    private static bool Code(string code) => code is "Ok" or "Busy" or "Rejected" or "NotAllocated" or "NotAdmitted"
        or "Pending" or "OperationConflict" or "OperationExpired" or "RoomLost" or "StaleRoute" or "StaleConnection"
        or "InvalidResumeToken" or "SessionExpired" or "AlreadyInRoom" or "RoomFull" or "NotRoomMember" or "RoomNotFound"
        or "ControlUnavailable" or "ServiceUnavailable" or "OutcomeUnknown";
    private static bool Reason(string reason) => reason is "GameWon" or "GameDraw" or "PlayerLeft" or "ReconnectTimeout" or "WaitingTimeout"
        or "IdleTimeout" or "ServerStopping" or "RoomLost" or "ControlUnavailable" or "SimulationFaulted" or "ResultEncodingFailed" or "RoomOverloaded";

    private static bool ValidAuthentication(AuthenticateResultBody p)
    {
        if (p.RouteNull != p.ActiveMatchNull || p.Route != null &&
            (p.Route.RoomId != p.ActiveMatch.RoomId || p.Route.ControlEpoch != p.ActiveMatch.ControlEpoch))
        { return false; }
        return p.Code == "Ok" ? !p.PlayerIdNull && !p.ResumeTokenNull && p.Connection.ConnectionGeneration > 0 :
            p.PlayerIdNull && p.ResumeTokenNull && p.ActiveMatchNull;
    }

    private static bool ValidMatch(Match? value) => value != null && Uuid(value.ControlEpoch) && Uuid(value.RoomId);
    private static bool ValidIntent(MembershipIntent? intent) => intent?.Create is { } create
        ? Text(create.GameId) && Text(create.GameVersion) : ValidMatch(intent?.Join);
    private static bool ValidRoom(Room? value) => value != null && Uuid(value.ControlEpoch) && Uuid(value.RoomId)
        && Text(value.WorkerId) && Uuid(value.WorkerBootId) && Uuid(value.RoomIncarnation);
    private static bool ValidConnection(Connection? value) => value != null && Text(value.GatewayId) && Uuid(value.GatewayBootId)
        && Uuid(value.ConnectionId) && value.HasConnectionGeneration && value.ConnectionGeneration >= 0;

    private static bool ValidInventory(Inventory? inventory)
    {
        if (inventory == null)
        { return false; }
        var allocations = new HashSet<ByteString>();
        var rooms = new HashSet<ByteString>();
        foreach (var item in inventory.Items)
        {
            if (!Uuid(item.RoomId) || !Uuid(item.RoomIncarnation) || !Uuid(item.AllocationId) ||
                !(item.EndReasonNull || Reason(item.EndReason)) || !rooms.Add(item.RoomId) || !allocations.Add(item.AllocationId))
            { return false; }
        }
        return true;
    }

    private static bool ValidWorkers(WorkerList? workers)
    {
        if (workers == null || workers.Items.Count > 256)
        { return false; }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var peer in workers.Items)
        {
            if (!Text(peer.WorkerId) || !Uuid(peer.WorkerBootId) || !ids.Add(peer.WorkerId))
            { return false; }
        }
        return true;
    }
}
