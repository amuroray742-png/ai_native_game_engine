using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Server.Protocol.Messages;
using Google.Protobuf;

namespace AiNative.Server.Rooms
{
    public sealed record RoomMember(Guid PlayerId, int Seat, bool Online);

    /// <summary>Events 与 Observation 只随新 Tick 返回，缓存重发只确认命令。</summary>
    public sealed record RoomCommandReply(string RequestId, long RequestSequence, string Code, bool Consumed,
        long? InputSequence, long? Tick, bool? Accepted, string? RuleError, long Revision,
        ByteString? Events = null, ByteString? Observation = null, int? ActorSeat = null,
        string? Status = null, string? EndReason = null);

    public sealed record RoomFrame(string Status, string? EndReason, long Revision, long? Tick,
        ByteString Configuration, ByteString? Observation, int? Seat, IReadOnlyList<RoomMember> Players, long LastRequestSequence,
        RoomCommandReply? LastCommandResult);

    internal sealed record LeaveReceipt(TimeProvider Clock, long Timestamp, RoomFrame Reply)
    {
        internal bool IsCurrent => Clock.GetElapsedTime(Timestamp) < TimeSpan.FromSeconds(120);
    }

    internal sealed record ClosedMember(ConnectionRoute? Binding, bool Reachable, RoomFrame Snapshot,
        LeaveReceipt? Leave);

    public abstract class WorkerRoom : IAsyncDisposable
    {
        internal virtual Task<Guid[]> TakeExpiredMembersAsync() => Task.FromResult(Array.Empty<Guid>());
        public abstract Task Started { get; }
        public abstract Task Completion { get; }
        public abstract Task<RoomFrame> ClosedSummary { get; }
        public abstract Task<RoomFrame> AdmitAsync(Guid playerId);
        public abstract Task<RoomFrame> BindAsync(Guid playerId, ConnectionRoute connection);
        public abstract Task<RoomFrame> SynchronizeAsync(Guid playerId, ConnectionRoute connection);
        internal abstract Task<(RoomFrame Snapshot, bool Changed)> AbandonAdmissionAsync(Guid playerId, ConnectionRoute connection);
        public abstract Task<RoomFrame> DisconnectAsync(Guid playerId, ConnectionRoute connection);
        public abstract Task<RoomFrame> LeaveAsync(Guid playerId, ConnectionRoute connection);
        public abstract Task<RoomFrame> SnapshotAsync(Guid playerId);
        public abstract Task<RoomFrame> SnapshotAsync(Guid playerId, ConnectionRoute connection);
        public abstract Task<RoomFrame> CheckTimeoutsAsync();
        public abstract Task<RoomFrame> SetControlAvailableAsync(bool available);
        internal abstract Task FailPublicationAsync();
        public abstract Task<RoomCommandReply> SubmitAsync(RoomInput request);
        public abstract Task StopAsync(CancellationToken cancellationToken = default);
        public abstract ValueTask DisposeAsync();
        internal abstract IReadOnlyDictionary<Guid, ClosedMember> ClosedMembers { get; }
    }
}
