using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Hosting;
using AiNative.Server.Actors;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;

namespace AiNative.Server.Rooms
{
    internal sealed class HostedRoom : WorkerRoom
    {
        private readonly RoomActor<HostedRoomState> _actor;
        private readonly TaskCompletionSource<RoomFrame> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Dictionary<Guid, ClosedMember> _closedMembers = new();
        internal RoomPublication[] FinalEvents { get; private set; } = Array.Empty<RoomPublication>();
        internal override IReadOnlyDictionary<Guid, ClosedMember> ClosedMembers => _closedMembers;

        internal HostedRoom(RoomRoute route, Func<IHostedGame> create, RoomOptions options, Action notify, TimeProvider? clock = null)
        {
            _actor = new RoomActor<HostedRoomState>(route.RoomId, () => new HostedRoomState(route, create, options,
                clock ?? TimeProvider.System, RequestStop, WakeDeadline, notify, frames => FinalEvents = frames, _closed, _closedMembers));
            _ = ObserveExitAsync();
        }

        internal Task<RoomPublication[]> CollectPublicationsAsync() => _actor.Ask(room => room.CollectPublications());

        internal Task<(RoomFrame Reply, RoomPublication[] Frames)> ReadForDeliveryAsync(
            Guid player, ConnectionRoute connection, bool synchronize) => _actor.Ask(state =>
        {
            RoomFrame reply = synchronize ? state.Synchronize(player, connection) : state.MemberSnapshot(player, connection);
            // Events through this revision and the requested baseline must leave the actor together.
            return (reply, state.CollectPublications(omitCurrent: player));
        });

        internal override Task<Guid[]> TakeExpiredMembersAsync() => _actor.Ask(room => room.TakeExpiredMembers());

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
            return _actor.Ask(room => room.Submit(request), control: false, bytes: request.RetainedBytes,
                onRejected: result => Task.FromResult(new RoomCommandReply(request.RequestId, request.RequestSequence,
                    result == PostResult.Full ? "Busy" : "RoomLost", false, null, null, null, null, 0))).Unwrap();
        }

        /// <summary>停止接纳、在房间线程排空并释放游戏，等待线程退出。取消仅取消等待。</summary>
        public override Task StopAsync(CancellationToken cancellationToken = default) => _actor.StopAsync(cancellationToken);
        public override ValueTask DisposeAsync() => new(StopAsync());
        private void RequestStop() => _actor.RequestStop();

        private void WakeDeadline() => _actor.WakeDeadline();

        private async Task ObserveExitAsync()
        {
            try
            { await _actor.Completion.ConfigureAwait(false); }
            catch (Exception error) { _closed.TrySetException(error); }
        }
    }
}
