using System;
using System.Collections.Generic;
using AiNative.Server.Protocol.Wire;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Server.Protocol.Messages;

namespace AiNative.Server.Game
{
    public sealed record WorkerRoomEntry(Guid AllocationId, Guid RoomId, Guid RoomIncarnation, string? EndReason);
    public sealed record WorkerInventory(IReadOnlyList<WorkerRoomEntry> Rooms, bool Draining);

    /// <summary>向匹配 serviceId 和 bootId 的活动链路入队。成功仅表示队列接纳。</summary>
    public delegate bool SendWorkerMessage(ServerPeer target, Guid operationId, ServerEnvelope body);

    /// <summary>分派已注册 Worker 上经过认证、协议和角色校验的消息。同一链路内按房间或分配操作保序，不同房间可并发。</summary>
    public interface IGameWorkerService
    {
        Task RetirementRequested { get; }
        Task SetControlAvailableAsync(bool available);
        Task<WorkerInventory> InventoryAsync();
        Task HandleAsync(ServerMessage message, CancellationToken token);
        Task PeerDisconnectedAsync(ServerPeer peer, CancellationToken token);
        Task DrainRoomsAsync(CancellationToken token);
        Task StopAsync(CancellationToken token);
    }
}
