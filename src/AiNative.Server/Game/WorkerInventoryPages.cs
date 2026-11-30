using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Serialization;

namespace AiNative.Server.Game;

// 一次只发一页并等待目录确认，以较小一端的实际帧预算为界。
internal sealed class WorkerInventoryPages(WorkerInventory inventory, ServerPeer local, ServerPeer lobby,
    Guid epoch, Guid operation, int limit)
{
    internal int NextOffset { get; private set; }
    internal bool FinalSent { get; private set; }

    internal (string Type, JsonElement Payload) Next()
    {
        if (FinalSent)
        { throw new InvalidOperationException("清单已全部发送。"); }
        int count = Math.Min(128, inventory.Rooms.Count - NextOffset);
        while (true)
        {
            bool final = NextOffset + count == inventory.Rooms.Count;
            string type = final ? "ReconcileWorker" : "WorkerInventoryPage";
            var page = JsonSerializer.SerializeToElement(new
            {
                offset = NextOffset.ToString(CultureInfo.InvariantCulture),
                rooms = inventory.Rooms.Skip(NextOffset).Take(count),
                inventory.Draining
            }, JsonSerializerOptions.Web);
            if (ServerCodec.Encode(type, operation, local, lobby, epoch, page, epoch).Length <= limit)
            {
                NextOffset += count;
                FinalSent = final;
                return (type, page);
            }
            if (count <= 1)
            { throw new IOException("控制帧预算不足以容纳一个房间摘要。"); }
            count /= 2;
        }
    }
}
