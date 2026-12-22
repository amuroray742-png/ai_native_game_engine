using System;
using System.Collections.Generic;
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

namespace AiNative.Server.Rooms;

public class RoomWorkerService : IGameWorkerService
{
    private readonly bool _synchronizeOnSecondSeat;
    private readonly ServerPeer _lobby;
    private readonly SendWorkerMessage _send;
    private readonly RoomDirectory _directory;
    private readonly ConditionalWeakTable<WorkerRoom, RoomDelivery> _deliveries = new();
    private readonly Task _closures;
    private readonly DepartureOutbox _departures;
    private readonly CancellationTokenSource _retryStop = new();
    private readonly Task _retry;
    private readonly ServerLog? _log;

    /// <summary>创建双席固定步 Worker。房间线程在第二席入房时创建游戏，双方同步后开始推进。
    /// readCommand 校验玩法正文并生成稳定的请求摘要。每隔 snapshotIntervalTicks 步发布一次权威快照。</summary>
    public static RoomWorkerService CreateRealtime(ServerPeer local, Guid epoch, ServerPeer lobby, SendWorkerMessage send,
        ServiceConfiguration service, Func<IRealtimeRoomGame> createGame, Func<ServerMessage, RoomInput> readCommand,
        int ticksPerSecond, int snapshotIntervalTicks, ServerLog? log = null)
    {
        ArgumentNullException.ThrowIfNull(readCommand);
        var factory = TwoPlayerRoom.RealtimeFactory(createGame, ticksPerSecond, snapshotIntervalTicks, TimeProvider.System);
        return new RoomWorkerService(local, epoch, lobby, send, service, factory, readCommand, publishFrames: true, log);
    }

    /// <summary>每次分配新房间时在房间线程之外读取一份不可变设置。读取失败会拒绝本次分配。
    /// 房间开始游戏时在自己的线程上使用这份设置，现有房间不重新读取。</summary>
    public static RoomWorkerService CreateRealtime<TSettings>(ServerPeer local, Guid epoch, ServerPeer lobby, SendWorkerMessage send,
        ServiceConfiguration service, Func<TSettings> readSettings, Func<TSettings, IRealtimeRoomGame> createGame,
        Func<ServerMessage, RoomInput> readCommand, int ticksPerSecond, int snapshotIntervalTicks, ServerLog? log = null)
    {
        ArgumentNullException.ThrowIfNull(readCommand);
        var factory = TwoPlayerRoom.RealtimeFactory(readSettings, createGame, ticksPerSecond, snapshotIntervalTicks, TimeProvider.System);
        return new RoomWorkerService(local, epoch, lobby, send, service, factory, readCommand, publishFrames: true, log);
    }

    /// <summary>房主在至少两名玩家同步后手动开局，最多四人。断线保留席位 30 秒，其他玩家继续模拟。</summary>
    public static RoomWorkerService CreateRealtimeMatch<TSettings>(ServerPeer local, Guid epoch, ServerPeer lobby, SendWorkerMessage send,
        ServiceConfiguration service, Func<TSettings> readSettings, Func<TSettings, IReadOnlyList<int>, Guid, IRealtimeMatchGame> createGame,
        Func<ServerMessage, RoomInput> readCommand, int ticksPerSecond, int snapshotIntervalTicks, ServerLog? log = null)
    {
        ArgumentNullException.ThrowIfNull(readCommand);
        var factory = PlayerRoom.MatchFactory(readSettings, createGame, ticksPerSecond, snapshotIntervalTicks, TimeProvider.System);
        return new RoomWorkerService(local, epoch, lobby, send, service, factory, readCommand, publishFrames: true, log,
            synchronizeOnSecondSeat: false);
    }

    /// <summary>手动回合房间只在请求完成后返回帧，第二席加入时同步开局。</summary>
    protected RoomWorkerService(ServerPeer local, Guid epoch, ServerPeer lobby, SendWorkerMessage send,
        ServiceConfiguration service, Func<RoomRoute, TwoPlayerRoom> createRoom,
        Func<ServerMessage, RoomInput> readCommand, ServerLog? log)
        : this(local, epoch, lobby, send, service, (route, _) => createRoom(route), readCommand, publishFrames: false, log)
    {
    }

    internal RoomWorkerService(ServerPeer local, Guid epoch, ServerPeer lobby, SendWorkerMessage send,
        ServiceConfiguration service, Func<RoomRoute, Action, WorkerRoom> createRoom,
        Func<ServerMessage, RoomInput> readCommand, bool publishFrames, ServerLog? log = null, bool synchronizeOnSecondSeat = true)
    {
        _synchronizeOnSecondSeat = synchronizeOnSecondSeat;
        _log = log;
        _lobby = lobby;
        _send = send;
        _departures = new DepartureOutbox(lobby, send);
        _directory = new RoomDirectory(epoch, local.ServiceId, local.BootId, service.GameId!, service.GameVersion!,
            service.ConfigurationDigest!, service.Budgets.MaxRoomThreads, route =>
            {
                var frames = publishFrames ? Channel.CreateBounded<bool>(1) : null;
                WorkerRoom room = createRoom(route, () => frames?.Writer.TryWrite(true));
                var delivery = new RoomDelivery(route, room, send, _directory!, _departures, readCommand, log);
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
            RoomAllocation result = allocate == null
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
        {
            await _departures.ConfirmAsync(message, _directory.ConfirmDepartureAsync);
            return;
        }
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
            RoomAdmission result = admit == null
                ? await _directory.QueryMembershipAsync(operation, player, route)
                : await _directory.AdmitAsync(operation, player, route);
            if (_synchronizeOnSecondSeat && admit != null && result.Code == "Ok" && result.Seat == 1)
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
            _ => throw new System.IO.InvalidDataException("Unexpected GameWorker message.")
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
                            envelope = WorkerWire.Envelope(route, connection, requestId, WorkerWire.Left(route));
                        }
                        else
                        {
                            RoomFrame snapshot = await _directory.GetRoomAsync(route, playerId, connection);
                            envelope = WorkerWire.Envelope(route, connection, requestId, WorkerWire.Snapshot(route, snapshot));
                        }
                        await _directory.WaitForClosedDeliveryAsync(route, token);
                        if (body.RoomRequest.RequestType == "LeaveRoom")
                        { await _departures.WaitForClientReceiptsAsync(token, route, playerId); }
                        _send(message.Source, message.OperationId, envelope);
                        return;
                    }
                    catch (RoomAdmissionException denied) { error = denied; }
                    catch (ArgumentException encoding) { error = new RoomAdmissionException("ResultEncodingFailed", encoding); }
                }
                WorkerWire.SendError(_send, message, route, connection, error.Code);
            }
        }
    }

    private RoomDelivery Delivery(WorkerRoom room) =>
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
        await foreach (ClosedRoom closed in _directory.ClosedRooms.ReadAllAsync())
        {
            if (closed.Source != null)
            {
                try
                { await Delivery(closed.Source).PublishClosedAsync(closed); }
                catch (Exception error)
                {
                    // 客户端通知发送失败时仍需告诉 Lobby，避免当前及后续房间一直留在目录中。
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
            closed.Published.TrySetResult();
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
        // 关闭投递在最后一次离房处理注册回执后执行。
        await _directory.WaitForClosedDeliveryAsync(null, token);
        await _departures.WaitForClientReceiptsAsync(token);
    }

    public virtual async Task StopAsync(CancellationToken token)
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
        }
    }
}
