using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Core;
using AiNative.Server.Actors;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;

namespace AiNative.Server.Rooms
{
    /// <summary>Worker 的内存房间入口。普通请求与可信控制请求共用 FIFO；返回的任务在房间线程完成业务处理后结算。</summary>
    public class PlayerRoom : WorkerRoom
    {
        private readonly RoomActor<PlayerRoomState> _actor;
        private readonly TaskCompletionSource<RoomFrame> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Dictionary<Guid, ClosedMember> _closedMembers = new();
        private readonly bool _trackExpiry;
        internal override IReadOnlyDictionary<Guid, ClosedMember> ClosedMembers => _closedMembers;

        internal PlayerRoom(RoomRoute route, Func<PlayerRoom, PlayerRoomState> createState, bool trackExpiry = false)
        {
            ArgumentNullException.ThrowIfNull(route);
            _trackExpiry = trackExpiry;
            _actor = new RoomActor<PlayerRoomState>(route.RoomId, () => createState(this));
            _ = ObserveExitAsync();
        }

        internal static Func<RoomRoute, Action, PlayerRoom> MatchFactory<TSettings>(Func<TSettings> readSettings,
            Func<TSettings, IReadOnlyList<int>, Guid, IRealtimeMatchGame> create, int ticksPerSecond, int snapshotIntervalTicks, TimeProvider clock)
        {
            ArgumentNullException.ThrowIfNull(readSettings);
            ArgumentNullException.ThrowIfNull(create);
            ArgumentOutOfRangeException.ThrowIfZero(ticksPerSecond);
            var timing = new SimulationTiming(ticksPerSecond);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(snapshotIntervalTicks);
            var options = new RoomOptions(2, 4, "host", ContinueOnDisconnect: true, ContinueOnLeave: true, ReconnectSeconds: 30);
            return (route, frameReady) =>
            {
                var settings = readSettings();
                return new PlayerRoom(route, room => new RealtimeRoomState(room, route, seats => create(settings, seats, route.RoomId),
                    frameReady, clock, timing.TicksPerSecond, snapshotIntervalTicks, options), trackExpiry: true);
            };
        }

        internal override Task<Guid[]> TakeExpiredMembersAsync() =>
            _trackExpiry ? _actor.Ask(room => room.TakeExpiredMembers()) : base.TakeExpiredMembersAsync();

        internal bool Overloaded => _actor.Overloaded;
        internal void CompleteClose(RoomFrame summary) => _closed.TrySetResult(summary);
        internal void CloseMember(Guid player, ClosedMember member) => _closedMembers.Add(player, member);

        public override Task Started => _actor.Started;
        public override Task Completion => _actor.Completion;
        public override Task<RoomFrame> ClosedSummary => _closed.Task;

        public override Task<RoomFrame> AdmitAsync(Guid playerId) => _actor.Ask(room => room.Admit(playerId));
        public override Task<RoomFrame> BindAsync(Guid playerId, ConnectionRoute connection) => _actor.Ask(room => room.Bind(playerId, connection));
        public override Task<RoomFrame> SynchronizeAsync(Guid playerId, ConnectionRoute connection) => _actor.Ask(room => room.Synchronize(playerId, connection));
        internal override Task<(RoomFrame Snapshot, bool Changed)> AbandonAdmissionAsync(Guid playerId, ConnectionRoute connection) =>
            _actor.Ask(room => room.AbandonAdmission(playerId, connection));
        public override Task<RoomFrame> DisconnectAsync(Guid playerId, ConnectionRoute connection) => _actor.Ask(room => room.Disconnect(playerId, connection));
        public override Task<RoomFrame> LeaveAsync(Guid playerId, ConnectionRoute connection) => _actor.Ask(room => room.Leave(playerId, connection));
        public override Task<RoomFrame> SnapshotAsync(Guid playerId) => _actor.Ask(room => room.MemberSnapshot(playerId), control: false);
        public override Task<RoomFrame> SnapshotAsync(Guid playerId, ConnectionRoute connection) =>
            _actor.Ask(room => room.MemberSnapshot(playerId, connection), control: false);
        public override Task<RoomFrame> CheckTimeoutsAsync() => _actor.Ask(room => room.Snapshot());
        public override Task<RoomFrame> SetControlAvailableAsync(bool available) => _actor.Ask(room => room.SetControlAvailable(available));

        internal override Task FailPublicationAsync() => _actor.Ask(room =>
        {
            room.Terminate("ResultEncodingFailed", faulted: true);
            return true;
        });

        /// <summary>只接收入口已映射的请求。邮箱未接纳时返回未消费的 Busy 或 RoomLost。</summary>
        public override Task<RoomCommandReply> SubmitAsync(RoomInput request)
        {
            ArgumentNullException.ThrowIfNull(request);
            return _actor.AskDeferred(room => room.Submit(request), control: false, bytes: request.RetainedBytes,
                onRejected: result => new RoomCommandReply(request.RequestId, request.RequestSequence,
                    result == PostResult.Full ? "Busy" : "RoomLost", false, null, null, null, null, 0));
        }

        /// <summary>停止接纳、在房间线程排空并释放游戏，等待线程退出。取消仅取消等待。</summary>
        public override Task StopAsync(CancellationToken cancellationToken = default) => _actor.StopAsync(cancellationToken);
        public override ValueTask DisposeAsync() => new(StopAsync());
        internal void RequestStop() => _actor.RequestStop();

        internal void WakeDeadline() => _actor.WakeDeadline();

        private async Task ObserveExitAsync()
        {
            try
            { await _actor.Completion.ConfigureAwait(false); }
            catch (Exception error) { _closed.TrySetException(error); }
        }
    }
}
