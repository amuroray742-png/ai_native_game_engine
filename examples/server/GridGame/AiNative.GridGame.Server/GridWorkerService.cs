using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Server.Configuration;
using AiNative.Server.Diagnostics;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Wire;

namespace AiNative.GridGame.Server;

/// <summary>已注册 GameWorker 的业务入口。按认证信封分派，房间只收到 C# 请求。</summary>
public sealed record RealtimeWorkerOptions(Func<IRealtimeRoomGame> CreateGame, Func<ServerMessage, GridRoomRequest> ReadCommand);

public sealed class GridWorkerService : IGameWorkerService
{
    private readonly ServerPeer _lobby;
    private readonly SendWorkerMessage _send;
    private readonly GridRoomDirectory _directory;
    private readonly ConditionalWeakTable<GridGameRoom, GridRoomDelivery> _deliveries = new();
    private readonly Task _closures;
    private readonly GridDepartureOutbox _departures;
    private readonly CancellationTokenSource _retryStop = new();
    private readonly Task _retry;
    private readonly GridRoomTraceOptions? _trace;
    private readonly ServerLog? _log;

    public GridWorkerService(ServerPeer local, Guid epoch, ServerPeer lobby, SendWorkerMessage send,
        ServiceConfiguration service, JsonElement configuration, ulong seed, GridRoomTraceOptions? trace = null, ServerLog? log = null,
        RealtimeWorkerOptions? realtime = null)
    {
        _trace = trace;
        _log = log;
        _lobby = lobby;
        _send = send;
        _departures = new GridDepartureOutbox(lobby, send);
        _directory = new GridRoomDirectory(epoch, local.ServiceId, local.BootId, service.GameId!, service.GameVersion!,
            service.ConfigurationDigest!, service.Budgets.MaxRoomThreads, route =>
            {
                var frames = realtime == null ? null : Channel.CreateBounded<bool>(1);
                GridGameRoom room = realtime == null ? GridGameRoom.Create(route, configuration, seed, trace: trace)
                    : new GridGameRoom(route, realtime.CreateGame, () => frames!.Writer.TryWrite(true), TimeProvider.System);
                var delivery = new GridRoomDelivery(route, room, send, _directory!, _departures, log, realtime?.ReadCommand);
                _deliveries.Add(room, delivery);
                if (frames != null)
                { delivery.StartPublishing(frames); }
                return room;
            }, maxRooms: service.Budgets.MaxRooms);
        _closures = DeliverClosuresAsync();
        _retry = _departures.RetryAsync(_retryStop.Token);
    }

    public async Task HandleAsync(ServerMessage message, CancellationToken token)
    {
        var body = message.Envelope;
        if (body.AllocateRoom != null || body.QueryAllocation != null)
        {
            var allocate = body.AllocateRoom;
            Guid allocationId = ServerUuid.Read(allocate?.AllocationId ?? body.QueryAllocation.AllocationId);
            GridAllocationResult result = allocate == null
                ? await _directory.QueryAllocationAsync(allocationId)
                : await _directory.AllocateAsync(allocationId, ServerUuid.Read(allocate.RoomId),
                    allocate.GameId, allocate.GameVersion, allocate.ConfigurationDigest);
            var reply = new AllocationResultBody { AllocationId = WireUuid.Encode(allocationId), Code = result.Code };
            if (result.Route != null)
            { reply.Route = result.Route.ToWire(); }
            else
            { reply.RouteNull = true; }
            Reply(message, new ServerEnvelope { AllocationResult = reply });
            return;
        }
        if (body.ControlHeartbeatResult != null)
        { return; }
        RoomRoute route = message.Room!;
        if (body.MembershipLeftAck != null)
        { _departures.Confirm(message); return; }
        if (body.AbandonSeat is { } abandon)
        {
            Guid membership = ServerUuid.Read(abandon.MembershipOperationId);
            Guid player = ServerUuid.Read(abandon.PlayerId);
            ConnectionRoute lost = message.Connection!;
            string code = "Ok";
            try
            {
                if (await _directory.MemberOperationAsync(route, player) != membership)
                { code = "NotRoomMember"; }
                else
                {
                    var delivery = Delivery(await _directory.ResolveAsync(route));
                    await delivery.AbandonAdmissionAsync(player, lost, token);
                }
            }
            catch (RoomAdmissionException e) { code = e.Code; }
            Reply(message, new ServerEnvelope
            {
                SeatAbandoned = new SeatAbandonedBody
                {
                    MembershipOperationId = abandon.MembershipOperationId,
                    PlayerId = abandon.PlayerId,
                    Route = route.ToWire(),
                    Connection = lost.ToWire(),
                    Code = code
                }
            });
            return;
        }
        if (body.AdmitPlayer != null || body.QueryMembership != null)
        {
            var admit = body.AdmitPlayer;
            Guid operation = ServerUuid.Read(admit?.MembershipOperationId ?? body.QueryMembership.MembershipOperationId);
            Guid player = ServerUuid.Read(admit?.PlayerId ?? body.QueryMembership.PlayerId);
            GridMembershipResult result = admit == null
                ? await _directory.QueryMembershipAsync(operation, player, route)
                : await _directory.AdmitAsync(operation, player, route);
            if (admit != null && result.Code == "Ok" && result.Seat == 1)
            {
                try
                {
                    var delivery = Delivery(await _directory.ResolveAsync(route));
                    await delivery.PublishInitialBoardAsync(token);
                }
                catch (RoomAdmissionException) { /* 入席已提交，终止通过 RoomClosed 独立交付。 */ }
            }
            var reply = new MembershipResultBody
            {
                MembershipOperationId = WireUuid.Encode(operation),
                PlayerId = WireUuid.Encode(player),
                Route = route.ToWire(),
                Code = result.Code
            };
            if (result.Seat.HasValue)
            { reply.Seat = result.Seat.Value; }
            else
            { reply.SeatNull = true; }
            Reply(message, new ServerEnvelope { MembershipResult = reply });
            return;
        }

        ConnectionRoute connection = message.Connection!;
        Guid playerId = body.BodyCase switch
        {
            ServerEnvelope.BodyOneofCase.BindPlayer => ServerUuid.Read(body.BindPlayer.PlayerId),
            ServerEnvelope.BodyOneofCase.RelayCommand => ServerUuid.Read(body.RelayCommand.PlayerId),
            ServerEnvelope.BodyOneofCase.RoomRequest => ServerUuid.Read(body.RoomRequest.PlayerId),
            ServerEnvelope.BodyOneofCase.GatewayRouteLost => Guid.Empty,
            _ => throw new System.IO.InvalidDataException("Unexpected GridGame Worker message.")
        };
        try
        {
            var delivery = Delivery(await _directory.ResolveAsync(route));
            await delivery.DispatchAsync(message, playerId, connection, token);
        }
        catch (RoomAdmissionException error)
        {
            if (body.BindPlayer != null)
            {
                string code = error.Code == "ResultEncodingFailed" ? "RoomLost" : error.Code;
                Reply(message, new ServerEnvelope
                {
                    BindingResult = new BindingResultBody
                    {
                        PlayerId = WireUuid.Encode(playerId),
                        Route = route.ToWire(),
                        Connection = connection.ToWire(),
                        Code = code
                    }
                });
            }
            else if (body.GatewayRouteLost == null)
            {
                string requestId = body.RelayCommand?.RequestId ?? body.RoomRequest.RequestId;
                if (error.Code == "RoomLost" && body.RoomRequest != null &&
                    body.RoomRequest.RequestType is "GetRoom" or "LeaveRoom")
                {
                    try
                    {
                        ServerEnvelope envelope;
                        if (body.RoomRequest.RequestType == "LeaveRoom")
                        {
                            await _directory.LeaveAsync(route, playerId, connection);
                            envelope = GridWorkerWire.Envelope(route, connection, requestId, GridWorkerWire.Left(route));
                        }
                        else
                        {
                            GridRoomSnapshot snapshot = await _directory.GetRoomAsync(route, playerId, connection);
                            envelope = GridWorkerWire.Envelope(route, connection, requestId, GridWorkerWire.Snapshot(route, snapshot));
                        }
                        _send(message.Source, message.OperationId, envelope);
                        return;
                    }
                    catch (RoomAdmissionException denied) { error = denied; }
                    catch (ArgumentException encoding) { error = new RoomAdmissionException("ResultEncodingFailed", encoding); }
                }
                GridWorkerWire.SendError(_send, message, route, connection, error.Code);
            }
        }
    }

    private GridRoomDelivery Delivery(GridGameRoom room) =>
        _deliveries.TryGetValue(room, out var delivery) ? delivery : throw new InvalidOperationException("房间尚未装配。");

    private void Reply(ServerMessage request, ServerEnvelope response)
    {
        if (!_send(request.Source, request.OperationId, response))
        { throw new System.IO.IOException("回复未能入队。"); }
    }

    public async Task PeerDisconnectedAsync(ServerPeer peer, CancellationToken token)
    {
        // 物理链路失效只影响这个网关进程当前持有的连接代次。
        await Task.WhenAll(_deliveries.Select(pair => pair.Value.GatewayLostAsync(peer, token)));
    }

    private async Task DeliverClosuresAsync()
    {
        await foreach (GridClosedRoom closed in _directory.ClosedRooms.ReadAllAsync())
        {
            if (closed.Source != null)
            {
                try
                { await Delivery(closed.Source).PublishClosedAsync(closed); }
                catch (Exception error)
                {
                    // A failed client notification must not strand this or later rooms in Lobby.
                    _log?.Write("room-close-notification-failed", NLog.LogLevel.Error, error.GetType().Name, room: closed.Route);
                }
            }
            _send(_lobby, Guid.NewGuid(), new ServerEnvelope
            {
                RoomClosed = new RoomClosedBody
                {
                    Route = closed.Route.ToWire(),
                    Reason = closed.Summary.EndReason!
                }
            });
        }
    }

    public Task<WorkerInventory> InventoryAsync() => _directory.InventoryAsync();

    public async Task SetControlAvailableAsync(bool available)
    {
        await _directory.SetControlAvailableAsync(available);
        await Task.WhenAll(_deliveries.Select(pair => pair.Value.NotifyControlAsync(available)));
    }

    public Task RetirementRequested => _directory.RetirementRequested;

    public async Task DrainRoomsAsync(CancellationToken token)
    {
        var capacity = await _directory.BeginDrainAsync();
        if (!_send(_lobby, Guid.NewGuid(), new ServerEnvelope
        {
            CapacityReport = new CapacityReportBody
            {
                ActiveThreads = capacity.Active,
                ReservedThreads = capacity.Reserved,
                Draining = true
            }
        }))
        { throw new System.IO.IOException("排空通知未能交付 Lobby。"); }
        await _directory.RoomsDrained.WaitAsync(token);
    }

    public async Task StopAsync(CancellationToken token)
    {
        try
        {
            await _directory.StopAsync().WaitAsync(token);
            await _closures.WaitAsync(token);
        }
        finally
        {
            _retryStop.Cancel();
            await _retry.WaitAsync(token);
            if (_trace != null)
            { await _trace.Writer.CompleteAsync().WaitAsync(token); }
        }
    }
}
