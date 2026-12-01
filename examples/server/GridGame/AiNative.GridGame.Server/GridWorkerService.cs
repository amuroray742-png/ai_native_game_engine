using System;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Server.Configuration;
using AiNative.Server.Diagnostics;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;

namespace AiNative.GridGame.Server;

/// <summary>已注册 GameWorker 的业务入口。按认证信封分派，房间只收到 C# 请求。</summary>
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

    public GridWorkerService(ServerPeer local, Guid epoch, ServerPeer lobby, SendWorkerMessage send,
        ServiceConfiguration service, JsonElement configuration, ulong seed, GridRoomTraceOptions? trace = null, ServerLog? log = null)
    {
        _trace = trace;
        _lobby = lobby;
        _send = send;
        _departures = new GridDepartureOutbox(lobby, send);
        _directory = new GridRoomDirectory(epoch, local.ServiceId, local.BootId, service.GameId!, service.GameVersion!,
            service.ConfigurationDigest!, service.Budgets.MaxRoomThreads, route =>
            {
                GridGameRoom room = GridGameRoom.Create(route, configuration, seed, trace: trace);
                _deliveries.Add(room, new GridRoomDelivery(route, room, send, _directory!, _departures, log));
                return room;
            }, maxRooms: service.Budgets.MaxRooms);
        _closures = DeliverClosuresAsync();
        _retry = _departures.RetryAsync(_retryStop.Token);
    }

    public async Task HandleAsync(ServerMessage message, CancellationToken token)
    {
        JsonElement payload = message.Payload;
        if (message.Type is "AllocateRoom" or "QueryAllocation")
        {
            Guid allocationId = payload.GetProperty("allocationId").GetGuid();
            GridAllocationResult result = message.Type == "QueryAllocation"
                ? await _directory.QueryAllocationAsync(allocationId)
                : await _directory.AllocateAsync(allocationId, payload.GetProperty("roomId").GetGuid(),
                    payload.GetProperty("gameId").GetString()!, payload.GetProperty("gameVersion").GetString()!,
                    payload.GetProperty("configurationDigest").GetString()!);
            Reply(message, "AllocationResult", new { allocationId, result.Code, result.Route });
            return;
        }
        if (message.Type == "ControlHeartbeatResult")
        { return; }
        RoomRoute route = RoomRoute.Read(payload.GetProperty("route"));
        if (message.Type == "MembershipLeftAck")
        { _departures.Confirm(message); return; }
        if (message.Type == "AbandonSeat")
        {
            Guid membership = payload.GetProperty("membershipOperationId").GetGuid();
            Guid player = payload.GetProperty("playerId").GetGuid();
            var lost = ConnectionRoute.Read(payload.GetProperty("connection"));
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
            Reply(message, "SeatAbandoned", new
            {
                membershipOperationId = membership,
                playerId = player,
                route,
                connection = GridWorkerWire.Connection(lost),
                code
            });
            return;
        }
        if (message.Type is "AdmitPlayer" or "QueryMembership")
        {
            Guid operation = payload.GetProperty("membershipOperationId").GetGuid();
            Guid player = payload.GetProperty("playerId").GetGuid();
            GridMembershipResult result = message.Type == "QueryMembership"
                ? await _directory.QueryMembershipAsync(operation, player, route)
                : await _directory.AdmitAsync(operation, player, route);
            if (message.Type == "AdmitPlayer" && result.Code == "Ok" && result.Seat == 1)
            {
                try
                {
                    var delivery = Delivery(await _directory.ResolveAsync(route));
                    await delivery.PublishInitialBoardAsync(token);
                }
                catch (RoomAdmissionException) { /* 入席已提交，终止通过 RoomClosed 独立交付。 */ }
            }
            Reply(message, "MembershipResult", new { membershipOperationId = operation, playerId = player, route, result.Code, result.Seat });
            return;
        }

        ConnectionRoute connection = ConnectionRoute.Read(payload.GetProperty("connection"));
        Guid playerId = message.Type == "GatewayRouteLost" ? Guid.Empty : payload.GetProperty("playerId").GetGuid();
        try
        {
            var delivery = Delivery(await _directory.ResolveAsync(route));
            await delivery.DispatchAsync(message, playerId, connection, token);
        }
        catch (RoomAdmissionException error)
        {
            if (message.Type == "BindPlayer")
            {
                string code = error.Code == "ResultEncodingFailed" ? "RoomLost" : error.Code;
                Reply(message, "BindingResult", new { playerId, route, connection = GridWorkerWire.Connection(connection), code });
            }
            else if (message.Type != "GatewayRouteLost")
            {
                string requestId = payload.GetProperty("requestId").GetString()!;
                if (error.Code == "RoomLost" && message.Type == "RoomRequest" &&
                    payload.GetProperty("requestType").GetString() is "GetRoom" or "LeaveRoom")
                {
                    try
                    {
                        JsonElement envelope;
                        if (payload.GetProperty("requestType").GetString() == "LeaveRoom")
                        {
                            await _directory.LeaveAsync(route, playerId, connection);
                            envelope = GridWorkerWire.Envelope(route, connection, "RoomLeft", requestId, new { match = GridWorkerWire.Match(route) });
                        }
                        else
                        {
                            GridRoomSnapshot snapshot = await _directory.GetRoomAsync(route, playerId, connection);
                            envelope = GridWorkerWire.Envelope(route, connection, "RoomSnapshot", requestId, GridWorkerWire.Snapshot(route, snapshot));
                        }
                        _send(message.Source, "RoomEnvelope", message.OperationId, envelope);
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

    private void Reply(ServerMessage request, string type, object payload)
    {
        if (!_send(request.Source, type, request.OperationId, GridWorkerWire.Payload(payload)))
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
                await Delivery(closed.Source).PublishClosedAsync(closed);
            }
            _send(_lobby, "RoomClosed", Guid.NewGuid(), GridWorkerWire.Payload(new { route = closed.Route, reason = closed.Summary.EndReason }));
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
        if (!_send(_lobby, "CapacityReport", Guid.NewGuid(), GridWorkerWire.Payload(new
        {
            activeThreads = capacity.Active.ToString(CultureInfo.InvariantCulture),
            reservedThreads = capacity.Reserved.ToString(CultureInfo.InvariantCulture),
            draining = true
        })))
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
