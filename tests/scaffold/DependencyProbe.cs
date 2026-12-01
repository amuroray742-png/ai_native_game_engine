using System;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Physics.Jolt;

using var world = new JoltWorldFactory().Create();
world.Step(1f / 60f);
var direction = MessageDirection.ClientToServer;
var message = new ClientEnvelope { ProtocolVersion = MultiplayerCodec.Version, RequestId = "probe", Ping = new Heartbeat { Nonce = 42 } };
var frame = MultiplayerCodec.Encode(message, direction);
if (!MultiplayerCodec.TryDecode(frame, direction, out var decoded, out _) || decoded.Ping.Nonce != 42)
{
    throw new InvalidOperationException("Public protocol roundtrip failed.");
}
Console.WriteLine("Dependencies verified");
