using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Server.Actors;
using AiNative.Server.Protocol.Messages;

namespace AiNative.Server.Lifecycle;

/// <summary>网络、时钟和断链通知共用 FIFO，处理回调只同步修改本进程的控制状态。</summary>
internal sealed class ControlMailbox
{
    private abstract record Notice;
    private sealed record Incoming(ServerMessage Message) : Notice;
    private sealed record PeerChange(ServerPeer Peer, bool Connected) : Notice;
    private sealed record Quiesce(Action Applied) : Notice;
    private sealed record Maintenance : Notice;
    private static readonly Maintenance Tick = new();

    private sealed class Behavior(ControlRole role) : IActorBehavior<Notice>
    {
        public void OnStart() { }
        public void OnMessage(Notice notice)
        {
            switch (notice)
            {
                case Incoming incoming:
                    role.Handle(incoming.Message);
                    break;
                case PeerChange { Connected: true } change:
                    role.Connected(change.Peer);
                    break;
                case PeerChange change:
                    role.Disconnected(change.Peer);
                    break;
                case Quiesce drain when role is Lobby.LobbyDirectory lobby:
                    lobby.StopNewReservations();
                    drain.Applied();
                    break;
                case Maintenance:
                    role.Maintain();
                    break;
            }
        }
        public void OnStop() { }
    }

    private readonly SharedActor<Notice> _actor;
    private readonly Action _fault;
    private readonly Timer _maintenance;
    private int _stopping;

    internal ControlMailbox(string name, ControlRole role, Action fault)
    {
        _fault = fault;
        _actor = new(name, 256, 1024 * 1024, () => new Behavior(role), reservedControlMessages: 32, reservedControlBytes: 128 * 1024);
        _maintenance = new Timer(_ => Control(Tick), null, 1000, 1000);
        _ = ObserveAsync();
    }

    private async Task ObserveAsync()
    {
        try
        { await _actor.Completion.ConfigureAwait(false); }
        catch { _fault(); }
    }

    internal void Deliver(ServerMessage message)
    {
        if (Volatile.Read(ref _stopping) != 0)
        { return; }
        var result = _actor.Reference.TryPost(new Incoming(message), Encoding.UTF8.GetByteCount(message.Payload.GetRawText()) + 128);
        if (result != PostResult.Accepted)
        { throw new IOException("控制服务消息队列已满或停止。"); }
    }

    internal void QuiesceLobby(Action applied) => Control(new Quiesce(applied));
    internal void Connected(ServerPeer peer) => Control(new PeerChange(peer, true));
    internal void Disconnected(ServerPeer peer) => Control(new PeerChange(peer, false));

    private void Control(Notice notice)
    {
        if (Volatile.Read(ref _stopping) == 0 && _actor.Reference.TryPostControl(notice, 64) != PostResult.Accepted &&
            Volatile.Read(ref _stopping) == 0)
        { _fault(); }
    }

    internal async Task StopAsync(CancellationToken token)
    {
        Interlocked.Exchange(ref _stopping, 1);
        await _maintenance.DisposeAsync().ConfigureAwait(false);
        await _actor.StopAsync(token).ConfigureAwait(false);
    }
}
