using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Wire;

namespace AiNative.GridGame.Server;

/// <summary>终局单方离席只占用一次原成员操作名额。目录确认释放后才向对应连接报告 RoomLeft。</summary>
internal sealed class GridDepartureOutbox(ServerPeer lobby, SendWorkerMessage send)
{
    private sealed record Departure(Guid Membership, Guid Player, RoomRoute Route, ConnectionRoute Connection,
        ServerPeer Gateway, Guid Request, string RequestId);
    private readonly ConcurrentDictionary<Guid, Departure> _pending = new();

    internal void Publish(Guid membership, Guid player, RoomRoute route, ConnectionRoute connection, ServerMessage message)
    {
        string id = message.Envelope.RoomRequest.RequestId;
        var pending = new Departure(membership, player, route, connection, message.Source, message.OperationId, id);
        var current = _pending.GetOrAdd(membership, pending);
        if (current != pending)
        {
            GridWorkerWire.SendError(send, message, route, connection, "OutcomeUnknown");
            return;
        }
        Transmit(pending);
    }

    private void Transmit(Departure item) =>
        send(lobby, item.Membership, new ServerEnvelope
        {
            MembershipLeft = new MembershipLeftBody
            {
                MembershipOperationId = WireUuid.Encode(item.Membership),
                PlayerId = WireUuid.Encode(item.Player),
                Route = item.Route.ToWire()
            }
        });

    internal async Task RetryAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
            { RetryPending(); }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    internal void RetryPending()
    {
        foreach (var item in _pending.Values)
        { Transmit(item); }
    }

    internal void Confirm(ServerMessage message)
    {
        if (message.Source != lobby || !_pending.TryGetValue(message.OperationId, out var item) ||
            ServerUuid.Read(message.Envelope.MembershipLeftAck.MembershipOperationId) != item.Membership ||
            ServerUuid.Read(message.Envelope.MembershipLeftAck.PlayerId) != item.Player ||
            message.Room != item.Route ||
            !_pending.TryRemove(new System.Collections.Generic.KeyValuePair<Guid, Departure>(item.Membership, item)))
        { return; }
        send(item.Gateway, item.Request, GridWorkerWire.Envelope(item.Route, item.Connection, item.RequestId, GridWorkerWire.Left(item.Route)));
    }
}
