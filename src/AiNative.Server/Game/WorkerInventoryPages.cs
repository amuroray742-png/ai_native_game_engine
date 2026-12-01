using System;
using System.IO;
using System.Linq;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Serialization;
using AiNative.Server.Protocol.Wire;

namespace AiNative.Server.Game;

// 一次只发一页并等待目录确认，以较小一端的实际帧预算为界。
internal sealed class WorkerInventoryPages(WorkerInventory inventory, ServerPeer local, ServerPeer lobby,
    Guid epoch, Guid operation, int limit)
{
    internal int NextOffset { get; private set; }
    internal bool FinalSent { get; private set; }

    internal ServerEnvelope Next()
    {
        if (FinalSent)
        { throw new InvalidOperationException("清单已全部发送。"); }
        int count = Math.Min(128, inventory.Rooms.Count - NextOffset);
        while (true)
        {
            bool final = NextOffset + count == inventory.Rooms.Count;
            var entries = new Inventory();
            foreach (var entry in inventory.Rooms.Skip(NextOffset).Take(count))
            {
                var item = new InventoryEntry
                {
                    AllocationId = WireUuid.Encode(entry.AllocationId),
                    RoomId = WireUuid.Encode(entry.RoomId),
                    RoomIncarnation = WireUuid.Encode(entry.RoomIncarnation)
                };
                if (entry.EndReason == null)
                { item.EndReasonNull = true; }
                else
                { item.EndReason = entry.EndReason; }
                entries.Items.Add(item);
            }
            var page = final
                ? new ServerEnvelope { ReconcileWorker = new() { Offset = NextOffset, Rooms = entries, Draining = inventory.Draining } }
                : new ServerEnvelope { WorkerInventoryPage = new() { Offset = NextOffset, Rooms = entries, Draining = inventory.Draining } };
            if (ServerCodec.Encode(page, operation, local, lobby, epoch, epoch).Length <= limit)
            {
                NextOffset += count;
                FinalSent = final;
                return page;
            }
            if (count <= 1)
            { throw new IOException("控制帧预算不足以容纳一个房间摘要。"); }
            count /= 2;
        }
    }
}
