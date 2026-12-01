using System;
using System.IO;
using System.Linq;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Serialization;
using AiNative.Server.Protocol.Wire;
using Google.Protobuf;
using Xunit;

namespace AiNative.Server.Tests.Protocol;

public sealed class ServerCodecTests
{
    private static readonly ServerPeer Worker = new("worker-1", Guid.NewGuid(), ServerRole.Game);
    private static readonly ServerPeer Lobby = new("lobby-1", Guid.NewGuid(), ServerRole.Lobby);
    private static readonly Guid Epoch = Guid.NewGuid();

    [Fact]
    public void HeartbeatRoundTripsWithAuthenticatedPeers()
    {
        byte[] bytes = Heartbeat();
        Assert.True(ServerCodec.TryDecode(bytes, Context(), out ServerMessage? message, out ServerMessageError error));
        Assert.Equal(ServerMessageError.None, error);
        Assert.Equal(Worker, message!.Source);
        Assert.Equal(Lobby, message.Target);
        Assert.Equal(Epoch, message.ControlEpoch);
        Array.Fill(bytes, (byte)0);
        Assert.Equal(1, message.Envelope.ControlHeartbeat.Nonce);
    }

    [Fact]
    public void SourceTargetAndEpochMustMatchAuthenticatedContext()
    {
        byte[] bytes = Heartbeat();
        AssertRejected(bytes, Context() with { Remote = Worker with { ServiceId = "worker-2" } }, ServerMessageError.StaleRoute);
        AssertRejected(bytes, Context() with { Remote = Worker with { BootId = Guid.NewGuid() } }, ServerMessageError.StaleRoute);
        AssertRejected(bytes, Context() with { Local = Lobby with { ServiceId = "lobby-2" } }, ServerMessageError.StaleRoute);
        AssertRejected(bytes, Context() with { Local = Lobby with { BootId = Guid.NewGuid() } }, ServerMessageError.StaleRoute);
        AssertRejected(bytes, Context() with { ControlEpoch = Guid.NewGuid() }, ServerMessageError.StaleRoute);
        AssertRejected(bytes, Context() with { ControlEpoch = null }, ServerMessageError.StaleRoute);
        AssertRejected(bytes, Context() with { Remote = Worker with { Role = ServerRole.Gateway } }, ServerMessageError.Unauthorized);
    }

    [Fact]
    public void NullEpochOnlyAllowedForExplicitWorkerRegistrationPhase()
    {
        var body = new ServerEnvelope
        {
            RegisterWorker = new RegisterWorkerBody
            { GameId = "grid", GameVersion = "1", ConfigurationDigest = new string('a', 64), MaxRoomThreads = 100 }
        };
        byte[] bytes = ServerCodec.Encode(body, Guid.NewGuid(), Worker, Lobby, null, Epoch, true);
        Assert.True(ServerCodec.TryDecode(bytes, Context() with { AllowRegistration = true }, out _, out _));
        AssertRejected(bytes, Context(), ServerMessageError.StaleRoute);
        var wrongType = ServerEnvelope.Parser.ParseFrom(bytes);
        wrongType.CapacityReport = new CapacityReportBody { ActiveThreads = 0, ReservedThreads = 1, Draining = false };
        AssertRejected(wrongType.ToByteArray(), Context() with { AllowRegistration = true }, ServerMessageError.StaleRoute);
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(null)]
    public void MissingAndNegativeCounterCannotBeEncoded(long? nonce)
    {
        var payload = new ServerEnvelope { ControlHeartbeat = new ControlHeartbeatBody() };
        if (nonce.HasValue)
        { payload.ControlHeartbeat.Nonce = nonce.Value; }
        Assert.Throws<ArgumentException>(() => ServerCodec.Encode(payload, Guid.NewGuid(), Worker, Lobby, Epoch, Epoch));
    }

    [Theory]
    [InlineData("08010802")] // duplicate counter
    [InlineData("0A0131")]   // string wire type
    [InlineData("08011000")] // additional payload field
    public void MalformedBodyIsRejectedAtWireBoundary(string nonce)
    {
        var envelope = ServerEnvelope.Parser.ParseFrom(Heartbeat());
        AssertRejected(WithBodyBytes(envelope, Convert.FromHexString(nonce)), Context(), ServerMessageError.InvalidMessage);
    }

    [Fact]
    public void VersionUnknownFieldsAndUnicodeAreRejected()
    {
        var original = Heartbeat();
        var envelope = ServerEnvelope.Parser.ParseFrom(original);
        envelope.ServerProtocolVersion = 3;
        AssertRejected(envelope.ToByteArray(), Context(), ServerMessageError.UnsupportedProtocolVersion);
        AssertRejected(original.Concat(Convert.FromHexString("F80700")).ToArray(), Context(), ServerMessageError.InvalidMessage);
        byte[] service = System.Text.Encoding.UTF8.GetBytes(Worker.ServiceId);
        int start = original.AsSpan().IndexOf(service);
        Assert.True(start > 0);
        original[start] = 0xff;
        AssertRejected(original, Context(), ServerMessageError.InvalidMessage);
        AssertRejected(new byte[ServerCodec.MaximumBytes + 1], Context(), ServerMessageError.InvalidMessage);
    }

    internal static byte[] WithBodyBytes(ServerEnvelope envelope, byte[] body)
    {
        int field = (int)envelope.BodyCase;
        var header = envelope.Clone();
        header.ClearBody();
        using var stream = new MemoryStream();
        header.WriteTo(stream);
        using (var writer = new CodedOutputStream(stream, leaveOpen: true))
        {
            writer.WriteTag(field, WireFormat.WireType.LengthDelimited);
            writer.WriteBytes(ByteString.CopyFrom(body));
            writer.Flush();
        }
        return stream.ToArray();
    }

    private static byte[] Heartbeat() => ServerCodec.Encode(new ServerEnvelope
    { ControlHeartbeat = new ControlHeartbeatBody { Nonce = 1 } }, Guid.NewGuid(), Worker, Lobby, Epoch, Epoch);
    private static ServerReceiveContext Context() => new(Lobby, Worker, Epoch);

    private static void AssertRejected(byte[] bytes, ServerReceiveContext context, ServerMessageError expected)
    {
        Assert.False(ServerCodec.TryDecode(bytes, context, out var message, out var error));
        Assert.Null(message);
        Assert.Equal(expected, error);
    }
}
