using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;

namespace AiNative.GridGame.Server;

/// <summary>终局单方离席只占用一次原成员操作名额。目录确认释放后才向对应连接报告 RoomLeft。</summary>
internal sealed class GridDepartureOutbox(ServerPeer lobby, SendWorkerMessage send)
{
    private sealed record Departure(Guid Membership, Guid Player, RoomRoute Route, ConnectionRoute Connection,
        ServerPeer Gateway, Guid Request, string RequestId);
    private readonly ConcurrentDictionary<Guid, Departure> _pending = new();

    internal void Publish(Guid membership, Guid player, RoomRoute route, ConnectionRoute connection, ServerMessage message)
    {
        string id = message.Payload.GetProperty("requestId").GetString()!;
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
        send(lobby, "MembershipLeft", item.Membership, GridWorkerWire.Payload(new
        { membershipOperationId = item.Membership, playerId = item.Player, route = item.Route }));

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
            message.Payload.GetProperty("membershipOperationId").GetGuid() != item.Membership ||
            message.Payload.GetProperty("playerId").GetGuid() != item.Player ||
            RoomRoute.Read(message.Payload.GetProperty("route")) != item.Route ||
            !_pending.TryRemove(new System.Collections.Generic.KeyValuePair<Guid, Departure>(item.Membership, item)))
        { return; }
        send(item.Gateway, "RoomEnvelope", item.Request, GridWorkerWire.Envelope(item.Route, item.Connection, "RoomLeft",
            item.RequestId, new { match = GridWorkerWire.Match(item.Route) }));
    }
}
