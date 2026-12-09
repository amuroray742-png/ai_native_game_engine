using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Server.Configuration;
using AiNative.Server.Game;
using AiNative.Server.Gateway;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.TestClient;
using AiNative.Server.Tests.Protocol;
using Google.Protobuf;
using Xunit;

namespace AiNative.Server.Tests.Gateway;

public sealed class GatewaySessionTests : IAsyncLifetime
{
    private sealed class Client : IGatewayClient
    {
        public Guid Id { get; } = Guid.NewGuid();
        internal bool Authenticated, Closing;
        internal readonly List<ClientEnvelope> Messages = new();
        public bool MarkAuthenticated() => Authenticated = true;
        public string CloseReason { get; private set; } = "test";
        public void CloseAfterFlush(string reason) { CloseReason = reason; Closing = true; }
        public void Close() => Closing = true;
        public bool TrySend(ByteString bytes)
        {
            Assert.True(MultiplayerCodec.TryDecode(bytes.Memory, MessageDirection.ServerToClient, out var message, out _));
            Messages.Add(message!);
            return true;
        }
    }

    private readonly Client _client = new();
    private readonly Guid _player = Guid.NewGuid(), _epoch = Guid.NewGuid();
    private readonly ServerPeer _auth = new("auth", Guid.NewGuid(), ServerRole.Auth);
    private readonly ServerPeer _lobby = new("lobby", Guid.NewGuid(), ServerRole.Lobby);
    private readonly ServerPeer _worker = new("worker", Guid.NewGuid(), ServerRole.Game);
    private readonly ServerPeer _gateway = new("gateway", Guid.NewGuid(), ServerRole.Gateway);
    private readonly GatewaySession _session;
    private readonly GatewayService _service;
    private readonly RoomRoute _room;
    private readonly List<(string Type, Guid Id, JsonElement Payload)> _sent = new();
    private bool _accept = true;

    public GatewaySessionTests()
    {
        _room = new(_epoch, Guid.NewGuid(), _worker.ServiceId, _worker.BootId, Guid.NewGuid());
        _service = new GatewayService(new ServiceConfiguration("gateway", ServerRole.Gateway, IPAddress.Loopback, null, 0,
            new string('a', 64), null, null, null, new ServerBudgets()), _gateway, _epoch, _lobby,
            (_, id, body) => { _sent.Add((body.BodyCase.ToString(), id, TestWire.Payload(body))); return _accept; }, _ => { }, _ => Assert.Fail());
        _service.Connected(_auth);
        _service.Connected(_worker);
        _session = new(_service, _client);
    }

    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() => _service.StopAsync(CancellationToken.None);

    [Fact]
    public void JoinWithNilEpochIsRejectedWithoutClosingAuthenticatedConnection()
    {
        Request("Hello", new { resumeToken = "original" });
        _session.Handle(LoginResult(null));
        Request("JoinRoom", new { match = new { controlEpoch = Guid.Empty, roomId = Guid.NewGuid() } });
        Assert.Equal("StaleRoute", _client.Messages.Last().Error.Code);
        Assert.False(_client.Closing);
    }

    [Fact]
    public void ReplacedBeforeAuthReplyCannotPublishWelcomeAndLateBindingGoesOffline()
    {
        Request("Hello", new { resumeToken = "original" });
        var reply = LoginResult(_room);
        _session.Handle(Message("SessionReplaced", _auth, Guid.NewGuid(), new { playerId = _player, connection = Connection() }));
        _session.Handle(reply);
        Assert.True(_client.Closing);
        Assert.False(_client.Authenticated);
        Assert.Equal("session-replaced", _client.CloseReason);
        Assert.Equal("Error", Assert.Single(_client.Messages).BodyCase.ToString());
        var loss = Assert.Single(_sent, s => s.Type == "GatewayRouteLost");
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(_room, JsonSerializerOptions.Web), loss.Payload.GetProperty("route")));
    }

    [Fact]
    public void NewGenerationRequiresOwnBaselineAndIgnoresStaleOrUnsolicitedResponses()
    {
        Request("Hello", new { resumeToken = "original" });
        _session.Handle(LoginResult(_room));
        Request("SubmitCommand", new { match = Match(), requestSequence = "1", expectedTick = "0", command = new { type = "EndTurn" } });
        Assert.Equal("RoomNotRunning", _client.Messages.Last().Error.Code);
        Assert.DoesNotContain(_sent, s => s.Type == "RelayCommand");
        Request("ResumeRoom", new { match = Match() });
        Guid current = _sent.Last().Id;
        var payload = new { code = "StaleConnection", match = Match() };
        void WorkerError(Guid op, object connection) => _session.Handle(Message("RoomEnvelope", _worker, op, new
        {
            route = _room,
            connection,
            message = new { protocolVersion = MultiplayerCodec.Version, type = "Error", requestId = "request", payload }
        }));
        WorkerError(Guid.NewGuid(), Connection());
        WorkerError(current, Connection(2));
        Assert.False(_client.Closing);
        WorkerError(current, Connection());
        Assert.True(_client.Closing);
        Assert.Equal("stale-connection", _client.CloseReason);
        Assert.Equal("StaleConnection", _client.Messages.Last().Error.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PipelineBoundsBothSerialAndScheduledCommands(bool scheduled)
    {
        Request("Hello", new { resumeToken = "original" });
        _session.Handle(LoginResult(_room));
        Request("ResumeRoom", new { match = Match() });
        var match = new MatchRef { ControlEpoch = WireUuid.Encode(_epoch), RoomId = WireUuid.Encode(_room.RoomId) };
        void Reply(ClientEnvelope frame)
        {
            frame.ProtocolVersion = MultiplayerCodec.Version;
            var envelope = new AiNative.Server.Protocol.Wire.ServerEnvelope
            {
                RoomEnvelope = new()
                {
                    Route = _room.ToWire(),
                    Connection = new ConnectionRoute(_gateway.ServiceId, _gateway.BootId, _client.Id, 3).ToWire(),
                    Message = ByteString.CopyFrom(MultiplayerCodec.Encode(frame, MessageDirection.ServerToClient))
                }
            };
            var codecContext = new ServerReceiveContext(_gateway, _worker, _epoch);
            var operation = frame.CommandResult == null ? _sent.Last() :
                _sent.Single(m => m.Type == "RelayCommand" && m.Payload.GetProperty("requestId").GetString() == frame.RequestId);
            var bytes = AiNative.Server.Protocol.Serialization.ServerCodec.Encode(envelope, operation.Id, _worker, _gateway, _epoch, _epoch);
            Assert.True(AiNative.Server.Protocol.Serialization.ServerCodec.TryDecode(bytes, codecContext, out var message, out _));
            _session.Handle(message!);
        }
        Reply(new ClientEnvelope
        {
            RequestId = "request",
            RoomSnapshot = new RoomSnapshot
            {
                Match = match,
                Revision = 1,
                Status = "Running",
                Seat = 0,
                Players = new RoomPlayers(),
                Configuration = ByteString.Empty,
                Tick = 0,
                Observation = ByteString.Empty,
                LastRequestSequence = 0,
                LastCommandResultNull = true,
                EndReasonNull = true
            }
        });
        var input = AiNative.GridGame.Multiplayer.Protocol.GridWireJson.EncodeCommand(JsonSerializer.SerializeToElement(new { type = "EndTurn" }));
        int limit = MultiplayerCodec.MaximumPipelinedCommands;
        for (int n = 1; n <= limit + 1; n++)
        {
            _session.Receive(new ClientEnvelope
            {
                RequestId = $"push-{n}",
                SubmitCommand = new SubmitCommand
                {
                    Match = match,
                    ExpectedTick = 0,
                    RequestSequence = n,
                    Command = input,
                    ScheduledInput = scheduled,
                    Pipelined = true
                }
            });
        }
        Assert.Equal($"push-{limit + 1}", _client.Messages.Last().RequestId);
        Assert.Equal("Busy", _client.Messages.Last().Error.Code);
        Request("GetRoom", new { match = Match() });
        Assert.Equal("Busy", _client.Messages.Last().Error.Code);
        for (int n = 1; n <= limit; n++)
        {
            Assert.Equal(scheduled ? limit : n, _sent.Count(m => m.Type == "RelayCommand"));
            Assert.Equal($"push-{n}", _sent.Where(m => m.Type == "RelayCommand").ElementAt(n - 1).Payload.GetProperty("requestId").GetString());
            Reply(new ClientEnvelope
            {
                RequestId = $"push-{n}",
                CommandResult = new CommandResult
                {
                    Match = match,
                    RequestSequence = n,
                    Consumed = true,
                    Accepted = true,
                    Code = "Ok",
                    InputSequence = n,
                    Tick = n,
                    Revision = n,
                    RuleErrorNull = true
                }
            });
        }
        Assert.Equal(limit, _client.Messages.Count(m => m.CommandResult != null));
    }

    [Fact]
    public void BackpressuredOfflineNoticeRetriesOnlyOriginalConnection()
    {
        Request("Hello", new { resumeToken = "original" });
        _session.Handle(LoginResult(_room));
        _accept = false;
        _session.Stop();
        _accept = true;
        _service.RetryDepartures();
        _service.RetryDepartures();
        var lost = _sent.Where(m => m.Type == "GatewayRouteLost").ToArray();
        Assert.Equal(2, lost.Length);
        Assert.True(JsonElement.DeepEquals(lost[0].Payload, lost[1].Payload));
    }

    [Fact]
    public void DisconnectDuringReservationAbandonsOnlyThatOperationAndConnection()
    {
        Request("Hello", new { resumeToken = "original" });
        _session.Handle(LoginResult(null));
        Request("CreateRoom", new { gameId = "grid-game", gameVersion = "1" });
        var reservation = _sent.Last(m => m.Type == "ReserveMembership");
        _session.Stop();
        var lost = _sent.Last(m => m.Type == "AbandonMembership").Payload;
        Assert.Equal(reservation.Id, lost.GetProperty("membershipOperationId").GetGuid());
        Assert.Equal(_player, lost.GetProperty("playerId").GetGuid());
        Assert.True(JsonElement.DeepEquals(reservation.Payload.GetProperty("connection"), lost.GetProperty("connection")));
    }

    [Fact]
    public async Task WorkerFinishesAcceptedBindsBeforeReportingGatewayLoss()
    {
        var window = new GatewayBindingWindow();
        Assert.True(window.TryEnter());
        Task finished = window.End();
        Assert.False(finished.IsCompleted);
        Assert.False(window.TryEnter());
        window.Exit();
        await finished.WaitAsync(TimeSpan.FromSeconds(1));
    }

    private object Connection(int generation = 3) => new { gatewayId = _gateway.ServiceId, gatewayBootId = _gateway.BootId, connectionId = _client.Id, connectionGeneration = generation.ToString(System.Globalization.CultureInfo.InvariantCulture) };
    private object Match() => new { controlEpoch = _epoch, roomId = _room.RoomId };

    private ServerMessage LoginResult(RoomRoute? route) => Message("AuthenticateResult", _auth, _sent.Last(s => s.Type == "Authenticate").Id,
        new { code = "Ok", connection = Connection(), playerId = _player, resumeToken = "original", activeMatch = route == null ? null : Match(), route });

    private ServerMessage Message(string type, ServerPeer source, Guid operation, object body)
    {
        var bytes = AiNative.Server.Protocol.Serialization.ServerCodec.Encode(TestWire.Body(type, JsonSerializer.SerializeToElement(body, JsonSerializerOptions.Web)), operation, source, _gateway, _epoch, _epoch);
        Assert.True(AiNative.Server.Protocol.Serialization.ServerCodec.TryDecode(bytes, new(_gateway, source, _epoch), out var message, out _));
        return message!;
    }

    private void Request(string type, object body)
    {
        var bytes = MultiplayerCodec.Encode(ClientWireJson.ReadRequest(type, "request", JsonSerializer.SerializeToElement(body)), MessageDirection.ClientToServer);
        Assert.True(MultiplayerCodec.TryDecode(bytes, MessageDirection.ClientToServer, out var message, out _));
        _session.Receive(message!);
    }
}
