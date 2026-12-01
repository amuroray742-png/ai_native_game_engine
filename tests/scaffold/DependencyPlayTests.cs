using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Physics.Jolt;
using NUnit.Framework;

public sealed class DependencyPlayTests
{
    [Test]
    public void JoltCreatesAndStepsAWorld()
    {
        using var world = new JoltWorldFactory().Create();
        Assert.That(world.Step(1f / 60f), Is.Empty);
    }

    [Test]
    public void NetworkPackageAndPublicProtocolAreAvailable()
    {
        Assert.That(typeof(AiNative.UnityCore.Network.IMessageClient).IsInterface, Is.True);
        var message = new ClientEnvelope
        {
            ProtocolVersion = MultiplayerCodec.Version,
            RequestId = "verify",
            Ping = new Heartbeat { Nonce = 42 }
        };
        var direction = MessageDirection.ClientToServer;
        byte[] frame = MultiplayerCodec.Encode(message, direction);
        Assert.That(MultiplayerCodec.TryDecode(frame, direction, out var decoded, out _), Is.True);
        Assert.That(decoded.Ping.Nonce, Is.EqualTo(42));
    }
}
