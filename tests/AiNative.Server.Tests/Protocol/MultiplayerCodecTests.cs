using System;
using System.Collections.Generic;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Multiplayer.Protocol.Wire;
using Google.Protobuf;
using Xunit;

namespace AiNative.Server.Tests.Protocol;

public sealed class MultiplayerCodecTests
{
    private static MatchRef Match() => new()
    {
        ControlEpoch = WireUuid.Encode(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff")),
        RoomId = WireUuid.Encode(Guid.Parse("3ecf360e-0afc-4988-90dd-93ba59255820"))
    };

    private static CommandResult Result() => new()
    {
        Match = Match(),
        RequestSequence = 2,
        Consumed = true,
        Code = "Ok",
        InputSequence = 1,
        Tick = 1,
        Accepted = true,
        Revision = 3,
        RuleErrorNull = true
    };

    private static RoomSnapshot Snapshot() => new()
    {
        Match = Match(),
        Revision = 0,
        Status = "WaitingForPlayers",
        Seat = 0,
        Players = new RoomPlayers(),
        Configuration = ByteString.Empty,
        TickNull = true,
        ObservationNull = true,
        LastRequestSequence = 0,
        LastCommandResultNull = true,
        EndReasonNull = true
    };

    [Fact]
    public void EightSeatsRequireEightDistinctPlayersInSeatOrder()
    {
        var snapshot = Snapshot();
        snapshot.Seat = 7;
        for (int i = 0; i < 8; i++)
        {
            snapshot.Players.Items.Add(new RoomPlayer { PlayerId = WireUuid.Encode(Guid.NewGuid()), Seat = i, Online = true });
        }
        var envelope = new ClientEnvelope { ProtocolVersion = MultiplayerCodec.Version, RoomSnapshot = snapshot };
        Assert.NotEmpty(MultiplayerCodec.Encode(envelope, MessageDirection.ServerToClient));
        snapshot.Seat = 8;
        Assert.Throws<ArgumentException>(() => MultiplayerCodec.Encode(envelope, MessageDirection.ServerToClient));
        snapshot.Seat = 7;
        snapshot.Players.Items[7].PlayerId = snapshot.Players.Items[0].PlayerId;
        Assert.Throws<ArgumentException>(() => MultiplayerCodec.Encode(envelope, MessageDirection.ServerToClient));
    }

    public static IEnumerable<object[]> Requests()
    {
        var match = new MatchRequest { Match = Match() };
        yield return Request(new ClientEnvelope { Hello = new Hello { ResumeTokenNull = true } });
        yield return Request(new ClientEnvelope { Hello = new Hello { ResumeToken = "resume-token" } });
        yield return Request(new ClientEnvelope { CreateRoom = new CreateRoom { GameId = "grid", GameVersion = "1" } });
        yield return Request(new ClientEnvelope { JoinRoom = match });
        yield return Request(new ClientEnvelope { ResumeRoom = match });
        yield return Request(new ClientEnvelope { GetRoom = match });
        yield return Request(new ClientEnvelope { LeaveRoom = match });
        yield return Request(new ClientEnvelope
        {
            SubmitCommand = new SubmitCommand
            { Match = Match(), ExpectedTick = 0, RequestSequence = 1, Command = ByteString.CopyFrom(0xff) }
        });
        yield return Request(new ClientEnvelope { Ping = new Heartbeat { Nonce = long.MaxValue } });
        yield return Request(new ClientEnvelope { Pong = new Heartbeat { Nonce = 0 } });
    }

    public static IEnumerable<object[]> Replies()
    {
        yield return Reply(new ClientEnvelope
        {
            Welcome = new Welcome
            {
                ControlEpoch = Match().ControlEpoch,
                PlayerId = Match().RoomId,
                ResumeToken = "token",
                ConnectionGeneration = 1,
                ActiveMatchNull = true
            }
        }, "id");
        yield return Reply(new ClientEnvelope { RoomSnapshot = Snapshot() }, null);
        var snapshot = Snapshot();
        snapshot.Status = "Running";
        snapshot.Tick = 0;
        snapshot.Observation = ByteString.Empty;
        snapshot.LastCommandResult = Result();
        yield return Reply(new ClientEnvelope { RoomSnapshot = snapshot }, "id");
        yield return Reply(new ClientEnvelope { RoomLeft = new MatchRequest { Match = Match() } }, "id");
        yield return Reply(new ClientEnvelope { CommandResult = Result() }, "id");
        yield return Reply(new ClientEnvelope
        {
            StateUpdate = new StateUpdate
            {
                Match = Match(),
                Revision = 1,
                Status = "Running",
                Tick = 1,
                InputSequence = 1,
                ActorSeat = 0,
                RequestSequence = 1,
                Accepted = true,
                RuleErrorNull = true,
                Events = ByteString.Empty,
                Observation = ByteString.Empty,
                EndReasonNull = true
            }
        }, null);
        yield return Reply(new ClientEnvelope
        {
            RoomStatus = new RoomStatus
            {
                Match = Match(),
                Revision = 1,
                Status = "Running",
                Players = new RoomPlayers(),
                EndReasonNull = true
            }
        }, null);
        yield return Reply(new ClientEnvelope { ServiceStatus = new ServiceStatus { Code = "ControlUnavailable", MatchNull = true } }, null);
        yield return Reply(new ClientEnvelope { Error = new Error { Code = "InvalidMessage", MatchNull = true, Message = "invalid" } }, null);
        yield return Reply(new ClientEnvelope { Ping = new Heartbeat { Nonce = 0 } }, null);
        yield return Reply(new ClientEnvelope { Pong = new Heartbeat { Nonce = 0 } }, "id");
    }

    [Theory]
    [MemberData(nameof(Requests))]
    [MemberData(nameof(Replies))]
    public void PublicMessagesRoundTripAndOwnTheirBytes(ClientEnvelope envelope, MessageDirection direction)
    {
        byte[] bytes = MultiplayerCodec.Encode(envelope, direction);
        Assert.True(MultiplayerCodec.TryDecode(bytes, direction, out var message, out var error));
        Assert.Equal(MessageError.None, error);
        Array.Fill(bytes, (byte)0);
        Assert.Equal(envelope, message);
    }

    [Fact]
    public void OnlyTheGatewayReplyToAnUplinkProbeCanCarryItsReceiveTime()
    {
        var pong = new Heartbeat { Nonce = 7, GatewayReceivedUnixMs = 100 };
        var message = new ClientEnvelope { ProtocolVersion = 2, RequestId = MultiplayerCodec.UplinkProbeRequestId, Pong = pong };
        Assert.True(MultiplayerCodec.TryDecode(message.ToByteArray(), MessageDirection.ServerToClient, out _, out _));
        AssertInvalid(message.ToByteArray(), MessageDirection.ClientToServer);
        message.RequestId = "keepalive";
        AssertInvalid(message.ToByteArray(), MessageDirection.ServerToClient);
        message.Ping = pong;
        AssertInvalid(message.ToByteArray(), MessageDirection.ClientToServer);
    }

    [Fact]
    public void GoldenPingAndUuidUsePublishedFieldNumbersAndNetworkOrder()
    {
        var request = new ClientEnvelope { ProtocolVersion = 2, RequestId = "a", Ping = new Heartbeat { Nonce = 0 } };
        Assert.Equal("0802120161CA01020800", Convert.ToHexString(MultiplayerCodec.Encode(request, MessageDirection.ClientToServer)));
        Assert.Equal("00112233445566778899AABBCCDDEEFF", Convert.ToHexString(Match().ControlEpoch.Span));
        Assert.True(WireUuid.TryDecode(Match().ControlEpoch, out var decoded));
        Assert.Equal(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), decoded);
        Assert.True(WireUuid.TryDecode(WireUuid.Encode(Guid.Empty), out var nil));
        Assert.Equal(Guid.Empty, nil);
    }

    [Theory]
    [InlineData("0802120161CA0100")]                 // absent nonce, as distinct from zero
    [InlineData("0802120161CA010408000801")]         // duplicate nested scalar
    [InlineData("0802120161CA01021800")]             // unknown nested field
    [InlineData("0802120161CA01020A00")]             // wrong nonce wire type
    [InlineData("0802120161CA01020800D201020800")]   // two arms of body
    [InlineData("08021201FFCA01020800")]             // malformed UTF-8
    [InlineData("08021201615200")]                   // missing hello token-or-null
    [InlineData("080212016152021000")]               // false null marker
    [InlineData("0802120161520510010A0174")]         // null and value simultaneously
    [InlineData("7B7D")]                             // v1 JSON frame
    public void InvalidWireIsRejectedBeforeItCanBeNormalized(string hex) =>
        AssertInvalid(Convert.FromHexString(hex), MessageDirection.ClientToServer);

    [Fact]
    public void PublicBoundsVersionDirectionAndIdsAreChecked()
    {
        var hello = new ClientEnvelope { ProtocolVersion = 1, RequestId = "x", Hello = new Hello { ResumeTokenNull = true } };
        Assert.False(MultiplayerCodec.TryDecode(hello.ToByteArray(), MessageDirection.ClientToServer, out _, out var error));
        Assert.Equal(MessageError.UnsupportedProtocolVersion, error);
        hello.ProtocolVersion = 2;
        AssertInvalid(hello.ToByteArray(), MessageDirection.ServerToClient);
        hello.ClearRequestId();
        AssertInvalid(hello.ToByteArray(), MessageDirection.ClientToServer);
        foreach (string id in new[] { "", "bad_id", new string('x', 65) })
        {
            hello.RequestId = id;
            AssertInvalid(hello.ToByteArray(), MessageDirection.ClientToServer);
        }
        AssertInvalid(new byte[MultiplayerCodec.MaximumBytes + 1], MessageDirection.ClientToServer);
        var unknown = ClientEnvelope.Parser.ParseFrom(Convert.FromHexString("0802120161CA01020800F80700"));
        Assert.Throws<ArgumentException>(() => MultiplayerCodec.Encode(unknown, MessageDirection.ClientToServer));
    }

    [Fact]
    public void SnapshotRejectsAbsentNullableFieldsAndDuplicatePlayers()
    {
        var message = new ClientEnvelope { ProtocolVersion = 2, RoomSnapshot = Snapshot() };
        message.RoomSnapshot.ClearTickValue();
        AssertInvalid(message.ToByteArray(), MessageDirection.ServerToClient);
        message.RoomSnapshot.Tick = 0;
        message.RoomSnapshot.Players.Items.Add(new RoomPlayer { PlayerId = Match().RoomId, Seat = 0, Online = true });
        message.RoomSnapshot.Players.Items.Add(new RoomPlayer { PlayerId = Match().RoomId, Seat = 1, Online = true });
        AssertInvalid(message.ToByteArray(), MessageDirection.ServerToClient);
    }

    [Fact]
    public void DepthLimitIncludesNestedMessagesAndOpaqueGameBytesStayOpaque()
    {
        byte[] bytes = new ClientEnvelope { ProtocolVersion = 2, RequestId = "x", GetRoom = new MatchRequest { Match = Match() } }.ToByteArray();
        Assert.False(WireValidation.TryValidate(bytes, ClientEnvelope.Descriptor, 1));
        Assert.True(WireValidation.TryValidate(bytes, ClientEnvelope.Descriptor, 16));
        var envelope = new ClientEnvelope
        {
            ProtocolVersion = 2,
            RequestId = "x",
            SubmitCommand = new SubmitCommand
            { Match = Match(), RequestSequence = 1, ExpectedTick = 0, Command = ByteString.CopyFrom(0xff, 0xff) }
        };
        Assert.True(MultiplayerCodec.TryDecode(envelope.ToByteArray(), MessageDirection.ClientToServer, out _, out _));
    }

    [Fact]
    public void IllegalNegativeCountersAndPushRequestIdAreRejected()
    {
        var message = new ClientEnvelope { ProtocolVersion = 2, RequestId = "x", Ping = new Heartbeat { Nonce = -1 } };
        AssertInvalid(message.ToByteArray(), MessageDirection.ClientToServer);
        message.ServiceStatus = new ServiceStatus { Code = "ControlAvailable", MatchNull = true };
        AssertInvalid(message.ToByteArray(), MessageDirection.ServerToClient);
    }

    private static object[] Request(ClientEnvelope envelope)
    {
        envelope.ProtocolVersion = 2;
        envelope.RequestId = "id";
        return new object[] { envelope, MessageDirection.ClientToServer };
    }

    private static object[] Reply(ClientEnvelope envelope, string? id)
    {
        envelope.ProtocolVersion = 2;
        if (id != null)
        { envelope.RequestId = id; }
        return new object[] { envelope, MessageDirection.ServerToClient };
    }

    private static void AssertInvalid(byte[] bytes, MessageDirection direction)
    {
        Assert.False(MultiplayerCodec.TryDecode(bytes, direction, out var message, out var error));
        Assert.Null(message);
        Assert.Equal(MessageError.InvalidMessage, error);
    }
}
