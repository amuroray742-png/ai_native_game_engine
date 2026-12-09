using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AiNative.Hosting;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Server.Diagnostics;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Wire;
using NLog;

namespace AiNative.Server.Rooms;

/// <summary>按房间串行提交操作和发布回复。这里的连接表只用于投递，准入由房间裁定。</summary>
internal sealed class RoomDelivery(RoomRoute route, WorkerRoom room, SendWorkerMessage send,
    RoomDirectory directory, DepartureOutbox departures, Func<ServerMessage, RoomInput> readCommand,
    ServerLog? log = null)
{
    private sealed record Recipient(Guid Player, ConnectionRoute Connection, bool Synchronized, bool HasBoard, long Revision = -1);

    private readonly SemaphoreSlim _order = new(1);
    private readonly Dictionary<Guid, Recipient> _recipients = new(2);

    private Task _publishing = Task.CompletedTask;
    private readonly Dictionary<Guid, Task> _scheduledReplies = new();
    private ChannelWriter<bool>? _frames;

    internal void StartPublishing(Channel<bool> frames)
    {
        _frames = frames.Writer;
        _publishing = PublishFramesAsync(frames.Reader);
    }

    private async Task PublishFramesAsync(ChannelReader<bool> frames)
    {
        try
        {
            await foreach (bool _ in frames.ReadAllAsync())
            {
                await _order.WaitAsync();
                try
                {
                    foreach (Guid departed in await room.TakeExpiredMembersAsync())
                    {
                        _recipients.Remove(departed);
                        Guid membership = await directory.MemberOperationAsync(route, departed);
                        departures.PublishTimeout(membership, departed, route);
                    }
                    await BroadcastFramesAsync();
                }
                finally { _order.Release(); }
            }
        }
        catch (RoomAdmissionException error) when (error.Code is "RoomLost" or "OutcomeUnknown" or "ResultEncodingFailed") { }
    }

    private async Task BroadcastFramesAsync(Guid? except = null)
    {
        if (room is HostedRoom hosted)
        {
            var failedPlayers = await SendPublicationsAsync(await hosted.CollectPublicationsAsync());
            foreach (var target in failedPlayers)
            { await DropIfCurrentAsync(target.Player, target.Connection); }
            return;
        }
        var failed = new List<Recipient>(2);
        foreach (var recipient in _recipients.Values.Where(item => item.Synchronized && item.Player != except))
        {
            RoomFrame frame;
            try
            { frame = await room.SnapshotAsync(recipient.Player, recipient.Connection); }
            catch (RoomAdmissionException denied) when (denied.Code is "NotRoomMember" or "StaleConnection")
            { failed.Add(recipient); continue; }
            if (!await SendAsync(recipient.Connection, null, WorkerWire.Snapshot(route, frame), Guid.NewGuid()))
            { failed.Add(recipient); }
        }
        foreach (var recipient in failed)
        { await DropIfCurrentAsync(recipient.Player, recipient.Connection); }
    }

    private async Task<HashSet<Recipient>> SendPublicationsAsync(IEnumerable<RoomPublication> frames, bool closing = false)
    {
        var failed = new HashSet<Recipient>();
        foreach (var frame in frames)
        {
            if (!_recipients.TryGetValue(frame.Player, out var target) || !target.Synchronized ||
                target.Connection != frame.Connection || target.Revision >= frame.Frame.Revision || failed.Contains(target))
            { continue; }
            try
            {
                if (!await SendAsync(target.Connection, null, WorkerWire.Snapshot(route, frame.Frame), Guid.NewGuid()))
                { failed.Add(target); }
                else
                { _recipients[frame.Player] = target with { Revision = frame.Frame.Revision }; }
            }
            catch (RoomAdmissionException error) when (closing && error.Code == "ResultEncodingFailed")
            { failed.Add(target); }
        }
        return failed;
    }

    private Task BroadcastMembershipAsync(RoomFrame snapshot, Guid? except = null) =>
        _frames == null ? BroadcastAsync(WorkerWire.Status(route, snapshot), except) : BroadcastFramesAsync(except);

    internal async Task DispatchAsync(ServerMessage message, Guid player, ConnectionRoute connection, CancellationToken token)
    {
        if (message.Envelope.RelayCommand is { ScheduledInput: true })
        {
            RoomInput input;
            try
            { input = readCommand(message); }
            catch (ProtocolException) { WorkerWire.SendError(send, message, route, connection, "InvalidMessage"); return; }
            if (!input.SupportsScheduledInput)
            { WorkerWire.SendError(send, message, route, connection, "InvalidMessage"); return; }
            await _order.WaitAsync(token);
            try
            {
                // Post to the room FIFO before releasing this link's receive queue. Only the definitive reply waits.
                Task previous = _scheduledReplies.GetValueOrDefault(player, Task.CompletedTask);
                _scheduledReplies[player] = DeliverScheduledAsync(previous, room.SubmitAsync(input), message, input);
            }
            finally { _order.Release(); }
            return;
        }
        // A fixed-step room must admit both peers' inputs before waiting for the next simulation step.
        if (room is HostedRoom && message.Envelope.RelayCommand != null)
        {
            RoomInput input;
            try
            { input = readCommand(message); }
            catch (ProtocolException) { WorkerWire.SendError(send, message, route, connection, "InvalidMessage"); return; }
            var reply = await room.SubmitAsync(input);
            await _order.WaitAsync(token);
            try
            { await DeliverResultAsync(message, input, reply); }
            finally { _order.Release(); }
            return;
        }
        await _order.WaitAsync(token);
        try
        {
            switch (message.Envelope.BodyCase)
            {
                case ServerEnvelope.BodyOneofCase.BindPlayer:
                    RoomFrame binding = await room.BindAsync(player, connection);
                    if (!_recipients.TryGetValue(player, out var previous) || previous.Connection != connection)
                    {
                        _recipients[player] = new Recipient(player, connection, false, false);
                        await BroadcastMembershipAsync(binding);
                    }
                    var bound = new BindingResultBody
                    {
                        PlayerId = WireUuid.Encode(player),
                        Route = route.ToWire(),
                        Connection = connection.ToWire(),
                        Code = "Ok"
                    };
                    if (!send(message.Source, message.OperationId, new ServerEnvelope { BindingResult = bound }))
                    { throw new IOException("绑定确认未能入队。"); }
                    break;
                case ServerEnvelope.BodyOneofCase.RelayCommand:
                    RoomInput request;
                    try
                    { request = readCommand(message); }
                    catch (ProtocolException)
                    {
                        WorkerWire.SendError(send, message, route, connection, "InvalidMessage");
                        break;
                    }
                    await RelayAsync(message, request);
                    break;
                case ServerEnvelope.BodyOneofCase.RoomRequest:
                    await RequestAsync(message, player, connection);
                    break;
                case ServerEnvelope.BodyOneofCase.GatewayRouteLost:
                    foreach (Recipient recipient in _recipients.Values.Where(item => item.Connection == connection).ToArray())
                    { await DisconnectAndNotifyAsync(recipient); }
                    break;
                default:
                    throw new InvalidDataException("Worker 收到不支持的内部消息。");
            }
        }
        catch (RoomAdmissionException error) when (message.Envelope.BodyCase is
            ServerEnvelope.BodyOneofCase.RoomRequest or ServerEnvelope.BodyOneofCase.RelayCommand &&
            error.Code is "ResultEncodingFailed" or "OutcomeUnknown")
        {
            // 先向发起者回报此次操作，再让关闭通知占用这条房间发送队列。
            WorkerWire.SendError(send, message, route, connection, error.Code);
        }
        finally { _order.Release(); }
    }

    internal async Task PublishInitialBoardAsync(CancellationToken token)
    {
        await _order.WaitAsync(token);
        try
        {
            foreach (Recipient recipient in _recipients.Values.Where(item => item.Synchronized && !item.HasBoard).ToArray())
            {
                RoomFrame snapshot = await room.SynchronizeAsync(recipient.Player, recipient.Connection);
                if (!await SendAsync(recipient.Connection, null, WorkerWire.Snapshot(route, snapshot), Guid.NewGuid()))
                { await DisconnectAndNotifyAsync(recipient); }
                else
                { _recipients[recipient.Player] = recipient with { HasBoard = true }; }
            }
        }
        finally { _order.Release(); }
    }

    private async Task RequestAsync(ServerMessage message, Guid player, ConnectionRoute connection)
    {
        string id = message.Envelope.RoomRequest.RequestId;
        if (room is HostedRoom hosted && message.Envelope.RoomRequest.RequestType is "GetRoom" or "ResumeRoom")
        {
            await ReadHostedRoomAsync(hosted, message, player, connection);
            return;
        }
        switch (message.Envelope.RoomRequest.RequestType)
        {
            case "GetRoom":
                RoomFrame current = await room.SnapshotAsync(player, connection);
                if (!await SendAsync(connection, id, WorkerWire.Snapshot(route, current), message.OperationId))
                { await DropIfCurrentAsync(player, connection); }
                break;
            case "ResumeRoom":
                RoomFrame baseline = await room.SynchronizeAsync(player, connection);
                var recipient = new Recipient(player, connection, true, baseline.Tick.HasValue, baseline.Revision);
                _recipients[player] = recipient;
                if (!await SendAsync(connection, id, WorkerWire.Snapshot(route, baseline), message.OperationId))
                { await DisconnectAndNotifyAsync(recipient); }
                else
                {
                    log?.Write("room-synchronized", LogLevel.Info, connection: connection, playerId: player, room: route, tick: baseline.Tick);
                    await BroadcastMembershipAsync(baseline, except: player);
                }
                break;
            case "LeaveRoom":
                Guid membership = await directory.MemberOperationAsync(route, player);
                RoomFrame left = await room.LeaveAsync(player, connection);
                bool firstDeparture = _recipients.Remove(player);
                if (left.Status is not ("Closed" or "Faulted"))
                { departures.Publish(membership, player, route, connection, message); }
                else
                { await SendAsync(connection, id, WorkerWire.Left(route), message.OperationId); }
                if (firstDeparture && left.Status != "Closed")
                { await BroadcastMembershipAsync(left); }
                break;
        }
    }

    private async Task ReadHostedRoomAsync(HostedRoom hosted, ServerMessage message, Guid player, ConnectionRoute connection)
    {
        bool synchronize = message.Envelope.RoomRequest.RequestType == "ResumeRoom";
        var (reply, publications) = await hosted.ReadForDeliveryAsync(player, connection, synchronize);
        var failed = await SendPublicationsAsync(publications);
        string id = message.Envelope.RoomRequest.RequestId;
        if (!failed.Any(r => r.Player == player && r.Connection == connection))
        {
            if (!_recipients.TryGetValue(player, out var recipient) || recipient.Connection != connection)
            {
                recipient = new Recipient(player, connection, false, false);
                _recipients[player] = recipient;
            }
            if (await SendAsync(connection, id, WorkerWire.Snapshot(route, reply), message.OperationId))
            {
                _recipients[player] = recipient with
                {
                    Synchronized = synchronize || recipient.Synchronized,
                    Connection = connection,
                    Revision = reply.Revision,
                    HasBoard = reply.Tick.HasValue
                };
                if (synchronize)
                { log?.Write("room-synchronized", LogLevel.Info, connection: connection, playerId: player, room: route, tick: reply.Tick); }
            }
            else
            { failed.Add(recipient); }
        }
        foreach (var recipient in failed)
        { await DropIfCurrentAsync(recipient.Player, recipient.Connection); }
    }

    private async Task DeliverScheduledAsync(Task previous, Task<RoomCommandReply> settlement, ServerMessage message, RoomInput input)
    {
        try
        {
            await previous;
            var result = await settlement;
            await _order.WaitAsync();
            try
            { await DeliverResultAsync(message, input, result); }
            finally { _order.Release(); }
        }
        catch (RoomAdmissionException error)
        { WorkerWire.SendError(send, message, route, input.Connection, error.Code); }
    }

    private async Task RelayAsync(ServerMessage message, RoomInput request)
    {
        RoomCommandReply result = await room.SubmitAsync(request);
        await DeliverResultAsync(message, request, result);
    }

    private async Task DeliverResultAsync(ServerMessage message, RoomInput request, RoomCommandReply result)
    {
        bool acknowledged = await SendAsync(request.Connection, result.RequestId,
            WorkerWire.Result(route, result), message.OperationId);
        if (result.Code == "SequenceConflict")
        {
            if (!_recipients.TryGetValue(request.PlayerId, out var target) || target.Connection != request.Connection)
            { return; }
            _recipients.Remove(request.PlayerId);
            RoomFrame current = await room.SnapshotAsync(request.PlayerId);
            await BroadcastMembershipAsync(current);
            return;
        }
        // 先排入本 Tick 的更新，再发布由发送失败产生的较新 RoomStatus。
        if (result.Events != null)
        {
            await BroadcastAsync(WorkerWire.StateUpdate(route, result),
                except: acknowledged ? null : request.PlayerId);
        }
        if (!acknowledged)
        { await DropIfCurrentAsync(request.PlayerId, request.Connection); }
    }

    private async ValueTask<bool> SendAsync(ConnectionRoute target, string? id, ClientEnvelope payload, Guid operation)
    {
        var gateway = new ServerPeer(target.GatewayId, target.GatewayBootId, ServerRole.Gateway);
        try
        {
            return send(gateway, operation, WorkerWire.Envelope(route, target, id, payload));
        }
        catch (ArgumentException error)
        {
            try
            { await room.FailPublicationAsync(); }
            catch (RoomAdmissionException ended) when (ended.Code == "RoomLost") { }
            throw new RoomAdmissionException("ResultEncodingFailed", error);
        }
    }

    private async Task BroadcastAsync(ClientEnvelope payload, Guid? except = null)
    {
        List<Recipient>? failed = null;
        foreach (Recipient recipient in _recipients.Values)
        {
            if (recipient.Synchronized && recipient.Player != except &&
                !await SendAsync(recipient.Connection, null, payload, Guid.NewGuid()))
            { (failed ??= new()).Add(recipient); }
        }
        if (failed == null)
        { return; }
        foreach (Recipient recipient in failed)
        { await DropIfCurrentAsync(recipient.Player, recipient.Connection); }
    }

    private async Task DropIfCurrentAsync(Guid player, ConnectionRoute connection)
    {
        if (_recipients.TryGetValue(player, out var recipient) && recipient.Connection == connection)
        { await DisconnectAndNotifyAsync(recipient); }
    }

    private async Task DisconnectAndNotifyAsync(Recipient recipient)
    {
        _recipients.Remove(recipient.Player);
        try
        {
            RoomFrame snapshot = await room.DisconnectAsync(recipient.Player, recipient.Connection);
            await BroadcastMembershipAsync(snapshot);
        }
        catch (RoomAdmissionException error) when (error.Code is "RoomLost" or "StaleConnection" or "NotRoomMember") { }
    }

    internal async Task AbandonAdmissionAsync(Guid player, ConnectionRoute connection, CancellationToken token)
    {
        await _order.WaitAsync(token);
        try
        {
            var (snapshot, changed) = await room.AbandonAdmissionAsync(player, connection);
            if (_recipients.TryGetValue(player, out var recipient) && recipient.Connection == connection)
            { _recipients.Remove(player); }
            if (changed)
            { await BroadcastMembershipAsync(snapshot); }
        }
        finally { _order.Release(); }
    }

    internal async Task NotifyControlAsync(bool available)
    {
        await _order.WaitAsync();
        try
        {
            await BroadcastAsync(new ClientEnvelope
            {
                ServiceStatus = new ServiceStatus
                {
                    Code = available ? "ControlAvailable" : "ControlUnavailable",
                    Match = WorkerWire.Match(route)
                }
            });
        }
        finally { _order.Release(); }
    }

    internal async Task GatewayLostAsync(ServerPeer gateway, CancellationToken token)
    {
        await _order.WaitAsync(token);
        try
        {
            var lost = _recipients.Values.Where(item => item.Connection.GatewayId == gateway.ServiceId &&
                item.Connection.GatewayBootId == gateway.BootId).ToArray();
            foreach (Recipient recipient in lost)
            { await DropIfCurrentAsync(recipient.Player, recipient.Connection); }
        }
        finally { _order.Release(); }
    }

    internal async Task PublishClosedAsync(ClosedRoom closed)
    {
        _frames?.TryComplete();
        await _publishing;
        await _order.WaitAsync();
        Task replies;
        try
        { replies = Task.WhenAll(_scheduledReplies.Values); }
        finally { _order.Release(); }
        await replies;
        await _order.WaitAsync();
        try
        {
            // The actor may have stopped before its publication task got a chance to drain the final events.
            if (room is HostedRoom hosted)
            {
                var remaining = hosted.FinalEvents.Where(frame => closed.Bindings.Any(binding =>
                    binding.PlayerId == frame.Player && binding.Connection == frame.Connection));
                await SendPublicationsAsync(remaining, closing: true);
            }
            ClientEnvelope status = WorkerWire.Status(route, closed.Summary);
            foreach (PlayerBinding binding in closed.Bindings)
            {
                if (_recipients.TryGetValue(binding.PlayerId, out var recipient) && recipient.Synchronized &&
                    recipient.Connection == binding.Connection)
                {
                    try
                    { await SendAsync(binding.Connection, null, status, Guid.NewGuid()); }
                    catch (RoomAdmissionException error) when (error.Code == "ResultEncodingFailed") { }
                }
            }
            _recipients.Clear();
        }
        finally { _order.Release(); }
    }
}
