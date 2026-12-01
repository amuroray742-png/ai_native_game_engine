using System;
using System.Collections.Generic;
using System.Linq;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Serialization;
using AiNative.Server.Protocol.Wire;
using Google.Protobuf;
using Xunit;

namespace AiNative.Server.Tests.Protocol;

public sealed class ServerRoutingTests
{
    private static readonly Guid Epoch = Guid.NewGuid();
    private static readonly ByteString Player = WireUuid.Encode(Guid.NewGuid());
    private static readonly ByteString Member = WireUuid.Encode(Guid.NewGuid());
    private static readonly ByteString Allocation = WireUuid.Encode(Guid.NewGuid());
    private static readonly ServerPeer Gateway = new("gateway-1", Guid.NewGuid(), ServerRole.Gateway);
    private static readonly ServerPeer Auth = new("auth-1", Guid.NewGuid(), ServerRole.Auth);
    private static readonly ServerPeer Lobby = new("lobby-1", Guid.NewGuid(), ServerRole.Lobby);
    private static readonly ServerPeer Worker = new("worker-1", Guid.NewGuid(), ServerRole.Game);
    private static readonly RoomRoute Room = new(Epoch, Guid.NewGuid(), Worker.ServiceId, Worker.BootId, Guid.NewGuid());
    private static readonly ConnectionRoute Connection = new(Gateway.ServiceId, Gateway.BootId, Guid.NewGuid(), 2);

    public static IEnumerable<object[]> Messages()
    {
        var route = Room.ToWire();
        var link = Connection.ToWire();
        var worker = new WorkerIdentity { WorkerId = Worker.ServiceId, WorkerBootId = route.WorkerBootId };
        var inventory = new Inventory
        {
            Items = { new InventoryEntry { AllocationId = Allocation, RoomId = route.RoomId,
            RoomIncarnation = route.RoomIncarnation, EndReasonNull = true } }
        };
        yield return Row(Gateway, Auth, new ServerEnvelope
        {
            LinkPing = new LinkPingBody
            { Nonce = 1 }
        });
        yield return Row(Auth, Gateway, new ServerEnvelope
        {
            LinkPong = new LinkPongBody
            { Nonce = 1 }
        });
        yield return Row(Gateway, Lobby, new ServerEnvelope
        {
            AbandonMembership = new AbandonMembershipBody
            { MembershipOperationId = Member, PlayerId = Player, Connection = link }
        });
        yield return Row(Lobby, Worker, new ServerEnvelope
        {
            AbandonSeat = new AbandonSeatBody
            { MembershipOperationId = Member, PlayerId = Player, Connection = link, Route = route }
        });
        yield return Row(Worker, Lobby, new ServerEnvelope
        {
            SeatAbandoned = new SeatAbandonedBody
            { MembershipOperationId = Member, PlayerId = Player, Connection = link, Route = route, Code = "Ok" }
        });
        yield return Row(Worker, Lobby, new ServerEnvelope
        {
            MembershipLeft = new MembershipLeftBody
            { MembershipOperationId = Member, PlayerId = Player, Route = route }
        });
        yield return Row(Lobby, Worker, new ServerEnvelope
        {
            MembershipLeftAck = new MembershipLeftAckBody
            { MembershipOperationId = Member, PlayerId = Player, Route = route }
        });
        yield return Row(Auth, Lobby, new ServerEnvelope
        {
            ClaimSession = new ClaimSessionBody
            { PlayerId = Player, Connection = link }
        });
        yield return Row(Auth, Gateway, new ServerEnvelope
        {
            SessionReplaced = new SessionReplacedBody
            { PlayerId = Player, Connection = link }
        });
        yield return Row(Gateway, Lobby, new ServerEnvelope
        {
            GatewayReadyQuery = new GatewayReadyQueryBody
            { Nonce = 1 }
        });
        yield return Row(Lobby, Gateway, new ServerEnvelope
        {
            GatewayReadyResult = new GatewayReadyResultBody
            { Nonce = 1, Workers = new WorkerList { Items = { worker } } }
        });
        yield return Row(Worker, Lobby, new ServerEnvelope
        {
            RegisterWorker = new RegisterWorkerBody
            { GameId = "grid", GameVersion = "1", ConfigurationDigest = new string('a', 64), MaxRoomThreads = 100 }
        });
        yield return Row(Lobby, Worker, new ServerEnvelope
        {
            WorkerInventoryPageResult = new WorkerInventoryPageResultBody
            { NextOffset = 1 }
        });
        yield return Row(Worker, Lobby, new ServerEnvelope
        {
            WorkerInventoryPage = new WorkerInventoryPageBody
            { Offset = 0, Draining = false, Rooms = inventory }
        });
        yield return Row(Worker, Lobby, new ServerEnvelope
        {
            ReconcileWorker = new ReconcileWorkerBody
            { Offset = 0, Draining = false, Rooms = inventory }
        });
        yield return Row(Lobby, Worker, new ServerEnvelope
        {
            WorkerResumeResult = new WorkerResumeResultBody
            { Code = "Ok" }
        });
        yield return Row(Lobby, Worker, new ServerEnvelope
        {
            ReconcileWorkerResult = new ReconcileWorkerResultBody
            { Code = "Ok" }
        });
        yield return Row(Worker, Lobby, new ServerEnvelope
        {
            WorkerResumed = new WorkerResumedBody
            { ReconciliationId = Member }
        });
        yield return Row(Lobby, Worker, new ServerEnvelope
        {
            RegisterWorkerResult = new RegisterWorkerResultBody
            { Code = "Ok" }
        });
        yield return Row(Worker, Lobby, new ServerEnvelope
        {
            CapacityReport = new CapacityReportBody
            { ActiveThreads = 1, ReservedThreads = 0, Draining = false }
        });
        yield return Row(Worker, Lobby, new ServerEnvelope
        {
            ControlHeartbeat = new ControlHeartbeatBody
            { Nonce = 1 }
        });
        yield return Row(Lobby, Worker, new ServerEnvelope
        {
            ControlHeartbeatResult = new ControlHeartbeatResultBody
            { Nonce = 1 }
        });
        yield return Row(Lobby, Worker, new ServerEnvelope
        {
            AllocateRoom = new AllocateRoomBody
            { AllocationId = Allocation, RoomId = route.RoomId, GameId = "grid", GameVersion = "1", ConfigurationDigest = new string('a', 64) }
        });
        yield return Row(Lobby, Worker, new ServerEnvelope
        {
            QueryAllocation = new QueryAllocationBody
            { AllocationId = Allocation }
        });
        yield return Row(Worker, Lobby, new ServerEnvelope
        {
            AllocationResult = new AllocationResultBody
            { AllocationId = Allocation, Code = "Ok", Route = route }
        });
        yield return Row(Auth, Lobby, new ServerEnvelope
        {
            ExpireIdleIdentity = new ExpireIdleIdentityBody
            { PlayerId = Player }
        });
        yield return Row(Lobby, Auth, new ServerEnvelope
        {
            ExpireIdleIdentityResult = new ExpireIdleIdentityResultBody
            { PlayerId = Player, Code = "Busy" }
        });
        yield return Row(Auth, Lobby, new ServerEnvelope
        {
            ResolveMembership = new ResolveMembershipBody
            { PlayerId = Player }
        });
        yield return Row(Lobby, Auth, new ServerEnvelope
        {
            ResolveMembershipResult = new ResolveMembershipResultBody
            { PlayerId = Player, Code = "Ok", MembershipOperationId = Member, Route = route }
        });
        yield return Row(Gateway, Lobby, new ServerEnvelope
        {
            ReserveMembership = new ReserveMembershipBody
            { MembershipOperationId = Member, PlayerId = Player, Connection = link, Intent = new MembershipIntent { Join = Room.ToMatch() } }
        });
        yield return Row(Gateway, Lobby, new ServerEnvelope
        {
            ReserveMembership = new ReserveMembershipBody
            { MembershipOperationId = Member, PlayerId = Player, Connection = link, Intent = new MembershipIntent { Create = new CreateIntent { GameId = "grid", GameVersion = "1" } } }
        });
        yield return Row(Lobby, Gateway, new ServerEnvelope
        {
            ReserveMembershipResult = new ReserveMembershipResultBody
            { MembershipOperationId = Member, PlayerId = Player, Code = "Ok", Route = route }
        });
        yield return Row(Lobby, Worker, new ServerEnvelope
        {
            AdmitPlayer = new AdmitPlayerBody
            { MembershipOperationId = Member, PlayerId = Player, Route = route }
        });
        yield return Row(Lobby, Worker, new ServerEnvelope
        {
            QueryMembership = new QueryMembershipBody
            { MembershipOperationId = Member, PlayerId = Player, Route = route }
        });
        yield return Row(Worker, Lobby, new ServerEnvelope
        {
            MembershipResult = new MembershipResultBody
            { MembershipOperationId = Member, PlayerId = Player, Route = route, Code = "Ok", Seat = 0 }
        });
        yield return Row(Gateway, Auth, new ServerEnvelope
        {
            Authenticate = new AuthenticateBody
            { Connection = link, ResumeTokenNull = true }
        });
        yield return Row(Auth, Gateway, new ServerEnvelope
        {
            AuthenticateResult = new AuthenticateResultBody
            { Code = "Ok", Connection = link, PlayerId = Player, ResumeToken = "opaque", ActiveMatch = Room.ToMatch(), Route = route }
        });
        yield return Row(Gateway, Auth, new ServerEnvelope
        {
            PrepareBinding = new PrepareBindingBody
            { PlayerId = Player, Route = route, Connection = link }
        });
        yield return Row(Auth, Worker, new ServerEnvelope
        {
            BindPlayer = new BindPlayerBody
            { PlayerId = Player, Route = route, Connection = link }
        });
        yield return Row(Auth, Gateway, new ServerEnvelope
        {
            PrepareBindingResult = new PrepareBindingResultBody
            { PlayerId = Player, Route = route, Connection = link, Code = "Ok" }
        });
        yield return Row(Worker, Auth, new ServerEnvelope
        {
            BindingResult = new BindingResultBody
            { PlayerId = Player, Route = route, Connection = link, Code = "Ok" }
        });
        yield return Row(Gateway, Worker, new ServerEnvelope
        {
            RoomRequest = new RoomRequestBody
            { PlayerId = Player, Route = route, Connection = link, RequestId = "resume-1", RequestType = "ResumeRoom" }
        });
        yield return Row(Gateway, Worker, new ServerEnvelope
        {
            GatewayRouteLost = new GatewayRouteLostBody
            { Route = route, Connection = link }
        });
        yield return Row(Worker, Lobby, new ServerEnvelope
        {
            RoomClosed = new RoomClosedBody
            { Route = route, Reason = "PlayerLeft" }
        });
        yield return Row(Lobby, Gateway, new ServerEnvelope
        {
            WorkerClosed = new WorkerClosedBody
            { WorkerId = Worker.ServiceId, WorkerBootId = route.WorkerBootId, Reason = "RoomLost" }
        });
        yield return Row(Gateway, Worker, Command());
        yield return Row(Worker, Gateway, RoomEnvelope(Room.RoomId, Epoch));
    }

    [Theory]
    [MemberData(nameof(Messages))]
    public void EveryMessageHasStrictPayloadAndAuthorizedRoundTrip(ServerPeer source, ServerPeer target, ServerEnvelope body)
    {
        byte[] bytes = ServerCodec.Encode(body, Guid.NewGuid(), source, target, Epoch, Epoch);
        var context = new ServerReceiveContext(target, source, Epoch);
        Assert.True(ServerCodec.TryDecode(bytes, context, out var decoded, out _));
        Assert.Equal(body.BodyCase, decoded!.Envelope.BodyCase);

        var envelope = decoded.Envelope;
        var field = ServerEnvelope.Descriptor.FindFieldByNumber((int)body.BodyCase);
        var payload = (IMessage)field.Accessor.GetValue(envelope);
        var unknown = payload.ToByteArray().Concat(Convert.FromHexString("F80700")).ToArray();
        Assert.False(ServerCodec.TryDecode(ServerCodecTests.WithBodyBytes(envelope, unknown), context, out _, out var error));
        Assert.Equal(ServerMessageError.InvalidMessage, error);
        payload.Descriptor.FindFieldByNumber(1).Accessor.Clear(payload);
        Assert.False(ServerCodec.TryDecode(envelope.ToByteArray(), context, out _, out error));
        Assert.Equal(ServerMessageError.InvalidMessage, error);
    }

    [Fact]
    public void EveryPublishedBodyCaseHasAnExample()
    {
        var cases = Messages().Select(row => ((ServerEnvelope)row[2]).BodyCase).Distinct().OrderBy(value => value);
        Assert.Equal(Enum.GetValues<ServerEnvelope.BodyOneofCase>().Where(value => value != ServerEnvelope.BodyOneofCase.None), cases);
    }

    [Fact]
    public void OnlyAuthCanClaimSessionsAndReadyListsRequireDistinctWorkerIdentities()
    {
        var claim = new ServerEnvelope { ClaimSession = new ClaimSessionBody { PlayerId = Player, Connection = Connection.ToWire() } };
        Assert.Throws<ArgumentException>(() => ServerCodec.Encode(claim, Guid.NewGuid(), Gateway, Lobby, Epoch, Epoch));
        var identity = new WorkerIdentity { WorkerId = Worker.ServiceId, WorkerBootId = WireUuid.Encode(Worker.BootId) };
        var duplicates = new ServerEnvelope
        {
            GatewayReadyResult = new GatewayReadyResultBody
            { Nonce = 1, Workers = new WorkerList { Items = { identity, identity } } }
        };
        Assert.Throws<ArgumentException>(() => ServerCodec.Encode(duplicates, Guid.NewGuid(), Lobby, Gateway, Epoch, Epoch));
    }

    [Fact]
    public void WelcomeInternalRouteMustMatchPublicMatchExactly()
    {
        var mismatch = Room.ToMatch();
        mismatch.RoomId = WireUuid.Encode(Guid.NewGuid());
        var payload = new ServerEnvelope
        {
            AuthenticateResult = new AuthenticateResultBody
            {
                Code = "Ok",
                Connection = Connection.ToWire(),
                PlayerId = Player,
                ResumeToken = "opaque",
                ActiveMatch = mismatch,
                Route = Room.ToWire()
            }
        };
        Assert.Throws<ArgumentException>(() => ServerCodec.Encode(payload, Guid.NewGuid(), Auth, Gateway, Epoch, Epoch));
    }

    [Theory]
    [InlineData("controlEpoch")]
    [InlineData("workerBootId")]
    [InlineData("gatewayBootId")]
    public void NestedBootAndEpochMustMatchEnvelope(string field)
    {
        var envelope = ServerEnvelope.Parser.ParseFrom(CommandBytes());
        var obsolete = WireUuid.Encode(Guid.NewGuid());
        switch (field)
        {
            case "controlEpoch":
                envelope.RelayCommand.Route.ControlEpoch = obsolete;
                break;
            case "workerBootId":
                envelope.RelayCommand.Route.WorkerBootId = obsolete;
                break;
            case "gatewayBootId":
                envelope.RelayCommand.Connection.GatewayBootId = obsolete;
                break;
        }
        Assert.False(ServerCodec.TryDecode(envelope.ToByteArray(), new(Worker, Gateway, Epoch), out _, out var error));
        Assert.Equal(ServerMessageError.StaleRoute, error);
    }

    [Fact]
    public void RoomActorChecksIncarnationPlayerAndConnectionGeneration()
    {
        Assert.True(ServerCodec.TryDecode(CommandBytes(), new(Worker, Gateway, Epoch), out var message, out _));
        var binding = new PlayerBinding(ServerUuid.Read(Player), Connection);
        Assert.Equal(ServerMessageError.None, ServerRouteValidation.CheckPlayer(message!, Room, binding));
        Assert.Equal(ServerMessageError.StaleRoute, ServerRouteValidation.CheckPlayer(message!, Room with { RoomIncarnation = Guid.NewGuid() }, binding));
        Assert.Equal(ServerMessageError.StaleRoute, ServerRouteValidation.CheckPlayer(message!, Room, binding with { Connection = Connection with { ConnectionGeneration = 3 } }));
        Assert.Equal(ServerMessageError.Unauthorized, ServerRouteValidation.CheckPlayer(message!, Room, binding with { PlayerId = Guid.NewGuid() }));
    }

    [Theory]
    [InlineData(ServerRole.Auth)]
    [InlineData(ServerRole.Lobby)]
    [InlineData(ServerRole.Game)]
    public void OnlyGatewayCanRelayCommands(ServerRole role)
    {
        Assert.False(ServerCodec.TryDecode(CommandBytes(), new(Worker, Gateway with { Role = role }, Epoch), out _, out var error));
        Assert.Equal(ServerMessageError.Unauthorized, error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RoomEnvelopeRejectsClientMessageForAnotherMatch(bool otherRoom)
    {
        var envelope = RoomEnvelope(otherRoom ? Guid.NewGuid() : Room.RoomId, otherRoom ? Epoch : Guid.NewGuid());
        Assert.Throws<ArgumentException>(() => ServerCodec.Encode(envelope, Guid.NewGuid(), Worker, Gateway, Epoch, Epoch));
    }

    private static ServerEnvelope RoomEnvelope(Guid roomId, Guid epoch)
    {
        var client = new ClientEnvelope
        {
            ProtocolVersion = MultiplayerCodec.Version,
            RoomStatus = new RoomStatus
            {
                Match = new MatchRef { ControlEpoch = WireUuid.Encode(epoch), RoomId = WireUuid.Encode(roomId) },
                Revision = 1,
                Status = "Running",
                Players = new RoomPlayers(),
                EndReasonNull = true
            }
        };
        return new ServerEnvelope
        {
            RoomEnvelope = new RoomEnvelopeBody
            {
                Route = Room.ToWire(),
                Connection = Connection.ToWire(),
                Message = ByteString.CopyFrom(MultiplayerCodec.Encode(client, MessageDirection.ServerToClient))
            }
        };
    }

    private static ServerEnvelope Command() => new()
    {
        RelayCommand = new RelayCommandBody
        {
            PlayerId = Player,
            Connection = Connection.ToWire(),
            Route = Room.ToWire(),
            RequestId = "command-1",
            RequestSequence = 1,
            ExpectedTick = 0,
            Command = ByteString.CopyFrom(0x1a, 0)
        }
    };

    private static object[] Row(ServerPeer source, ServerPeer target, ServerEnvelope body) => new object[] { source, target, body };
    private static byte[] CommandBytes() => ServerCodec.Encode(Command(), Guid.NewGuid(), Gateway, Worker, Epoch, Epoch);
}
