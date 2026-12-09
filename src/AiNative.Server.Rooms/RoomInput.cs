using System;
using System.Globalization;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Wire;
using Google.Protobuf;

namespace AiNative.Server.Rooms;

public class RoomInput
{
    protected RoomInput(ServerMessage message, RelayCommandBody relay)
    {
        OperationId = message.OperationId;
        Route = message.Room!;
        Connection = message.Connection!;
        PlayerId = ServerUuid.Read(relay.PlayerId);
        RequestId = relay.RequestId;
        RequestSequence = relay.RequestSequence;
        ExpectedTick = relay.ExpectedTick;
    }

    public ByteString Payload { get; protected init; } = ByteString.Empty;

    public bool SupportsScheduledInput { get; private init; }

    public bool StartsMatch { get; private init; }

    public static RoomInput FromPayload(ServerMessage message, ByteString canonical, bool supportsScheduledInput = false, bool startsMatch = false)
    {
        var relay = message.Envelope.RelayCommand;
        return new RoomInput(message, relay)
        {
            Payload = canonical,
            SupportsScheduledInput = supportsScheduledInput,
            StartsMatch = startsMatch,
            Digest = relay.ExpectedTick.ToString(CultureInfo.InvariantCulture) + "/" + canonical.ToBase64()
        };
    }

    public Guid OperationId { get; }
    public RoomRoute Route { get; }
    public ConnectionRoute Connection { get; }
    public Guid PlayerId { get; }
    public string RequestId { get; }
    public long RequestSequence { get; }
    public long ExpectedTick { get; }
    public string Digest { get; protected init; } = "";

    // 固定预算覆盖请求、路由、意图及字符串对象头，另计保留的 UTF-16 内容。
    public int RetainedBytes => 512 + sizeof(char) *
        (Route.WorkerId.Length + Connection.GatewayId.Length + RequestId.Length + Digest.Length) + Payload.Length;

}
