using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.GridGame.Hosting;
using AiNative.GridGame.Multiplayer.Protocol;
using AiNative.Server.Actors;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;
using Google.Protobuf;

namespace AiNative.GridGame.Server
{
    public sealed record GridRoomPlayer(Guid PlayerId, int Seat, bool Online);

    /// <summary>Events 与 Observation 只随新 Tick 返回，缓存重发只确认命令。</summary>
    public sealed record GridRoomReply(string RequestId, long RequestSequence, string Code, bool Consumed,
        long? InputSequence, long? Tick, bool? Accepted, string? RuleError, long Revision,
        ByteString? Events = null, ByteString? Observation = null, int? ActorSeat = null,
        string? Status = null, string? EndReason = null);

    public sealed record GridRoomSnapshot(string Status, string? EndReason, long Revision, long? Tick,
        ByteString Configuration, ByteString? Observation, int? Seat, IReadOnlyList<GridRoomPlayer> Players, long LastRequestSequence,
        GridRoomReply? LastCommandResult);

    internal sealed record GridLeaveReceipt(TimeProvider Clock, long Timestamp, GridRoomSnapshot Reply)
    {
        internal bool IsCurrent => Clock.GetElapsedTime(Timestamp) < TimeSpan.FromSeconds(120);
    }

    internal sealed record GridClosedMember(ConnectionRoute? Binding, bool Reachable, GridRoomSnapshot Snapshot,
        GridLeaveReceipt? Leave);

    /// <summary>Worker 的内存房间入口。普通请求与可信控制请求共用 FIFO；返回的任务在房间线程完成业务处理后结算。</summary>
    public sealed class GridGameRoom : IAsyncDisposable
    {
        private readonly RoomActor<GridGameRoomState> _actor;
        private readonly TaskCompletionSource<GridRoomSnapshot> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Dictionary<Guid, GridClosedMember> _closedMembers = new();
        internal IReadOnlyDictionary<Guid, GridClosedMember> ClosedMembers => _closedMembers;

        /// <summary>从服务器配置和种子开房。配置可在返回后释放；第二个席位加入时才创建对局。</summary>
        public static GridGameRoom Create(RoomRoute route, JsonElement configuration, ulong seed, TimeProvider? clock = null, GridRoomTraceOptions? trace = null)
        {
            var module = new GridGameModule();
            return new GridGameRoom(route, configuration, validated => module.CreatePlay(validated, seed), clock, trace);
        }

        /// <summary>工厂在第二次成功占席时在房间线程调用一次，须以传入的规范配置创建仅归本局所有的全新 GridHost。</summary>
        public GridGameRoom(RoomRoute route, JsonElement configuration, Func<JsonElement, GridHost> createHost, TimeProvider? clock = null, GridRoomTraceOptions? trace = null)
        {
            ArgumentNullException.ThrowIfNull(route);
            ArgumentNullException.ThrowIfNull(createHost);
            JsonElement ownedConfiguration = configuration.Clone();
            _actor = new RoomActor<GridGameRoomState>(route.RoomId, CreateState);
            _ = ObserveExitAsync();

            GridGameRoomState CreateState()
            {
                var roomTrace = trace == null ? null : new GridRoomTrace(route, trace);
                JsonElement validated;
                try
                { validated = new GridGameModule().ReadConfiguration(ownedConfiguration); }
                catch
                {
                    roomTrace?.Publish("InvalidConfiguration");
                    throw;
                }
                JsonElement board = JsonSerializer.SerializeToElement(new
                {
                    width = validated.GetProperty("width"),
                    height = validated.GetProperty("height"),
                    obstacles = validated.GetProperty("obstacles")
                });
                return new GridGameRoomState(route, GridWireJson.EncodeConfiguration(board), () => createHost(validated), clock ?? TimeProvider.System,
                    RequestStop, WakeDeadline, () => _actor!.Overloaded, _closed, _closedMembers,
                    roomTrace, validated);
            }
        }

        internal GridGameRoom(RoomRoute route, Func<IRealtimeRoomGame> start, Action frameReady, TimeProvider clock)
        {
            _actor = new RoomActor<GridGameRoomState>(route.RoomId, () =>
                new GridGameRoomState(route, ByteString.Empty, null, clock, RequestStop, WakeDeadline,
                    () => _actor!.Overloaded, _closed, _closedMembers, null, default, start, frameReady));
            _ = ObserveExitAsync();
        }

        public Task Started => _actor.Started;
        public Task Completion => _actor.Completion;
        public Task<GridRoomSnapshot> ClosedSummary => _closed.Task;

        public Task<GridRoomSnapshot> AdmitAsync(Guid playerId) => _actor.Ask(room => room.Admit(playerId));
        public Task<GridRoomSnapshot> BindAsync(Guid playerId, ConnectionRoute connection) => _actor.Ask(room => room.Bind(playerId, connection));
        public Task<GridRoomSnapshot> SynchronizeAsync(Guid playerId, ConnectionRoute connection) => _actor.Ask(room => room.Synchronize(playerId, connection));
        internal Task<(GridRoomSnapshot Snapshot, bool Changed)> AbandonAdmissionAsync(Guid playerId, ConnectionRoute connection) =>
            _actor.Ask(room => room.AbandonAdmission(playerId, connection));
        public Task<GridRoomSnapshot> DisconnectAsync(Guid playerId, ConnectionRoute connection) => _actor.Ask(room => room.Disconnect(playerId, connection));
        public Task<GridRoomSnapshot> LeaveAsync(Guid playerId, ConnectionRoute connection) => _actor.Ask(room => room.Leave(playerId, connection));
        public Task<GridRoomSnapshot> SnapshotAsync(Guid playerId) => _actor.Ask(room => room.MemberSnapshot(playerId), control: false);
        public Task<GridRoomSnapshot> SnapshotAsync(Guid playerId, ConnectionRoute connection) =>
            _actor.Ask(room => room.MemberSnapshot(playerId, connection), control: false);
        public Task<GridRoomSnapshot> CheckTimeoutsAsync() => _actor.Ask(room => room.Snapshot());
        public Task<GridRoomSnapshot> SetControlAvailableAsync(bool available) => _actor.Ask(room => room.SetControlAvailable(available));

        internal Task FailPublicationAsync() => _actor.Ask(room =>
        {
            room.Terminate("ResultEncodingFailed", faulted: true);
            return true;
        });

        /// <summary>只接收入口已映射的请求。邮箱未接纳时返回未消费的 Busy 或 RoomLost。</summary>
        public Task<GridRoomReply> SubmitAsync(GridRoomRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            return _actor.Ask(room => room.Submit(request), control: false, bytes: request.RetainedBytes,
                onRejected: result => Task.FromResult(new GridRoomReply(request.RequestId, request.RequestSequence,
                    result == PostResult.Full ? "Busy" : "RoomLost", false, null, null, null, null, 0))).Unwrap();
        }

        /// <summary>停止接纳、在房间线程排空并释放 GridHost，等待线程退出。取消仅取消等待。</summary>
        public Task StopAsync(CancellationToken cancellationToken = default) => _actor.StopAsync(cancellationToken);
        public ValueTask DisposeAsync() => new(StopAsync());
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
