using System;
using System.Threading;
using AiNative.Server.Protocol.Messages;
using Google.Protobuf;

namespace AiNative.Server.Rooms;

/// <summary>双人手动回合适配。每间房持有一个实例，只在房间线程的同步回调中使用。</summary>
public abstract class TurnRoomGame(ByteString configuration)
{
    private Adapter? _room;
    private Adapter Room
    {
        get
        {
            if (_room == null || _room.Owner != Thread.CurrentThread)
            {
                throw new InvalidOperationException("Turn callbacks must run on the owning room thread.");
            }
            return _room;
        }
    }

    protected long? Tick => Room.CurrentTick;
    protected long Revision => Room.CurrentRevision;
    protected string Status => Room.CurrentStatus;
    protected string? EndReason => Room.Reason;

    protected abstract ByteString? StartGame();
    protected abstract RoomCommandReply Apply(RoomInput request, int seat);
    protected abstract void DisposeGame();
    protected virtual bool RecordRejection(RoomInput request, RoomCommandReply reply) => true;
    protected virtual void FinishTrace(bool faulted) { }
    protected virtual void PublishTrace(string? failure) { }

    protected void Fail(string reason) => Room.Terminate(reason, faulted: true);
    protected RoomCommandReply Reject(RoomInput request, string code, bool consumed = false) =>
        Room.Rejection(request, code, consumed);
    protected void Commit(long tick, ByteString observation, bool accepted, string? outcome) =>
        Room.Commit(tick, observation, accepted, outcome);

    internal sealed class Adapter : PlayerRoomState
    {
        private readonly TurnRoomGame _game;
        internal Thread Owner { get; } = Thread.CurrentThread;

        internal Adapter(PlayerRoom room, RoomRoute route, TurnRoomGame game, TimeProvider clock)
            : base(room, route, game.Configuration, clock)
        {
            if (Interlocked.CompareExchange(ref game._room, this, null) != null)
            {
                throw new InvalidOperationException("A turn game cannot be shared between rooms.");
            }
            _game = game;
        }

        internal long? CurrentTick => Tick;
        internal long CurrentRevision => Revision;
        internal string CurrentStatus => Status;
        internal string? Reason => EndReason;
        internal RoomCommandReply Rejection(RoomInput request, string code, bool consumed) => Reject(request, code, consumed);
        internal void Commit(long tick, ByteString observation, bool accepted, string? outcome)
        {
            if (accepted)
            {
                RecordActivity();
            }
            if (outcome != null)
            {
                FinishGame(outcome);
            }
            PublishFrame(tick, observation);
        }

        protected override ByteString? StartGame() => _game.StartGame();
        protected override RoomCommandReply Apply(RoomInput request, int seat, Action<RoomCommandReply> complete) =>
            _game.Apply(request, seat);
        protected override void DisposeGame() => _game.DisposeGame();
        protected override bool RecordRejection(RoomInput request, RoomCommandReply reply) => _game.RecordRejection(request, reply);
        protected override void FinishTrace(bool faulted) => _game.FinishTrace(faulted);
        protected override void PublishTrace(string? failure) => _game.PublishTrace(failure);
    }

    private ByteString Configuration { get; } = configuration;
}
