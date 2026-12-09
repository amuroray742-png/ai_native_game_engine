using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Wire;

namespace AiNative.Server.Rooms;

/// <summary>离席复用原成员操作。目录确认释放后才向对应连接报告 RoomLeft。</summary>
internal sealed class DepartureOutbox(ServerPeer lobby, SendWorkerMessage send)
{
    private sealed record Departure(Guid Membership, Guid Player, RoomRoute Route, ConnectionRoute? Connection,
        ServerPeer? Gateway, Guid Request, string? RequestId);
    private sealed class Pending(Departure departure)
    {
        internal Departure Item { get; } = departure;
        internal TaskCompletionSource Delivered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly ConcurrentDictionary<Guid, Pending> _pending = new();

    internal void Publish(Guid membership, Guid player, RoomRoute route, ConnectionRoute connection, ServerMessage message)
    {
        string id = message.Envelope.RoomRequest.RequestId;
        var pending = new Departure(membership, player, route, connection, message.Source, message.OperationId, id);
        var current = _pending.GetOrAdd(membership, new Pending(pending));
        if (current.Item != pending)
        {
            WorkerWire.SendError(send, message, route, connection, "OutcomeUnknown");
            return;
        }
        Transmit(pending);
    }

    internal void PublishTimeout(Guid membership, Guid player, RoomRoute route)
    {
        var departure = new Departure(membership, player, route, null, null, Guid.Empty, null);
        Transmit(_pending.GetOrAdd(membership, new Pending(departure)).Item);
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
        { Transmit(item.Item); }
    }

    internal Task WaitForClientReceiptsAsync(CancellationToken token, RoomRoute? route = null, Guid? player = null) =>
        Task.WhenAll(_pending.Values.Where(p => p.Item.Gateway != null &&
            (route == null || (p.Item.Route == route && p.Item.Player == player))).Select(p => p.Delivered.Task)).WaitAsync(token);

    internal async Task ConfirmAsync(ServerMessage message, Func<RoomRoute, Guid, Guid, Task> release)
    {
        if (message.Source != lobby || !_pending.TryGetValue(message.OperationId, out var pending))
        { return; }
        var item = pending.Item;
        if (ServerUuid.Read(message.Envelope.MembershipLeftAck.MembershipOperationId) != item.Membership ||
            ServerUuid.Read(message.Envelope.MembershipLeftAck.PlayerId) != item.Player ||
            message.Room != item.Route)
        { return; }
        await release(item.Route, item.Player, item.Membership).ConfigureAwait(false);
        if (!_pending.TryRemove(new System.Collections.Generic.KeyValuePair<Guid, Pending>(item.Membership, pending)))
        { return; }
        try
        {
            if (item.Gateway != null && item.Connection != null)
            { send(item.Gateway, item.Request, WorkerWire.Envelope(item.Route, item.Connection, item.RequestId, WorkerWire.Left(item.Route))); }
        }
        finally { pending.Delivered.TrySetResult(); }
    }
}
