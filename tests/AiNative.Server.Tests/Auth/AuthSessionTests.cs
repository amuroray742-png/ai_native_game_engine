using System;
using System.Text.Json;
using AiNative.Server.Auth;
using AiNative.Server.Configuration;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Tests.Integration;
using Xunit;

namespace AiNative.Server.Tests.Auth;

public sealed class AuthSessionTests
{
    private readonly ControlFixture _f = new();
    private readonly AuthSessions _auth;
    public AuthSessionTests() => _auth = new AuthSessions(_f.Epoch, _f.Lobby, new ServerBudgets { MaxSessions = 1 },
        _f.Send, _f, () => Assert.Fail());

    [Fact]
    public void DuplicateLoginKeepsTokenGenerationAndConflictingBodyCannotCreateIdentity()
    {
        Guid id = Guid.NewGuid();
        var input = _f.Connection();
        var welcome = Login(input, id);
        Begin(input, id);
        Assert.True(JsonElement.DeepEquals(welcome, _f.Last("AuthenticateResult").Payload));
        Begin(_f.Connection(), id);
        Assert.Equal("OperationConflict", Result());
        Begin(_f.Connection(), Guid.NewGuid());
        Assert.Equal("Busy", Result());
        Begin(_f.Connection(), Guid.NewGuid(), Guid.NewGuid() + ".old");
        Assert.Equal("SessionExpired", Result());
        Begin(_f.Connection(), Guid.NewGuid(), _f.Epoch + ".invalid");
        Assert.Equal("InvalidResumeToken", Result());
    }

    [Fact]
    public void UnknownBindingHoldsPlayerUntilDirectoryConfirmsRoomHasGone()
    {
        var welcome = Login(_f.Connection(), Guid.NewGuid());
        Guid playerId = welcome.GetProperty("playerId").GetGuid();
        string token = welcome.GetProperty("resumeToken").GetString()!;
        var route = new RoomRoute(_f.Epoch, Guid.NewGuid(), _f.Worker.ServiceId, _f.Worker.BootId, Guid.NewGuid());
        Guid id = Guid.NewGuid();
        Begin(_f.Connection(), id, token);
        _f.Deliver(_auth, _f.Lobby, "ResolveMembershipResult", new { code = "Ok", playerId, membershipOperationId = Guid.NewGuid(), route }, id);
        var bind = _f.Last("BindPlayer");
        Begin(_f.Connection(), Guid.NewGuid(), token);
        Assert.Equal("Busy", Result());
        _f.Advance(5);
        _auth.Maintain();
        Assert.Equal(id, _f.Last("ResolveMembership").Id);
        Assert.True(JsonElement.DeepEquals(bind.Payload, _f.Last("BindPlayer").Payload));
        EmptyMembership(playerId, id);
        Assert.Equal("RoomLost", Result());
        var late = new { code = "Ok", playerId, route, connection = bind.Payload.GetProperty("connection") };
        _f.Deliver(_auth, _f.Worker, "BindingResult", late, id);
        Assert.Equal("RoomLost", Result());
        var recovered = Login(_f.Connection(), Guid.NewGuid(), token);
        Assert.Equal("3", recovered.GetProperty("connection").GetProperty("connectionGeneration").GetString());
    }

    [Fact]
    public void IdleIdentityFreesSlotOnlyAfterLobbyConfirmsRetirement()
    {
        var welcome = Login(_f.Connection(), Guid.NewGuid());
        Guid playerId = welcome.GetProperty("playerId").GetGuid();
        string token = welcome.GetProperty("resumeToken").GetString()!;
        _f.Advance(300);
        _auth.Maintain();
        EmptyMembership(playerId, _f.Last("ResolveMembership").Id);
        var first = _f.Last("ExpireIdleIdentity");
        Begin(_f.Connection(), Guid.NewGuid(), token);
        Assert.Equal("Busy", Result());
        _f.Deliver(_auth, _f.Lobby, "ExpireIdleIdentityResult", new { code = "Busy", playerId }, first.Id);
        Assert.Equal(playerId, Login(_f.Connection(), Guid.NewGuid(), token).GetProperty("playerId").GetGuid());
        _f.Advance(300);
        _auth.Maintain();
        EmptyMembership(playerId, _f.Last("ResolveMembership").Id);
        _f.Deliver(_auth, _f.Lobby, "ExpireIdleIdentityResult", new { code = "Ok", playerId }, _f.Last("ExpireIdleIdentity").Id);
        Begin(_f.Connection(), Guid.NewGuid(), token);
        Assert.Equal("InvalidResumeToken", Result());
        Assert.NotEqual(playerId, Login(_f.Connection(), Guid.NewGuid()).GetProperty("playerId").GetGuid());
    }

    private void Begin(object connection, Guid id, string? resumeToken = null) =>
        _f.Deliver(_auth, _f.Gateway, "Authenticate", new { connection, resumeToken }, id);

    private JsonElement Login(object connection, Guid id, string? token = null)
    {
        Begin(connection, id, token);
        Guid player = _f.Last("ResolveMembership").Payload.GetProperty("playerId").GetGuid();
        EmptyMembership(player, id);
        Assert.Equal("Ok", Result());
        return _f.Last("AuthenticateResult").Payload;
    }

    private void EmptyMembership(Guid playerId, Guid id) => _f.Deliver(_auth, _f.Lobby, "ResolveMembershipResult",
        new { code = "Ok", playerId, membershipOperationId = (Guid?)null, route = (object?)null }, id);
    private string Result() => ControlFixture.Code(_f.Last("AuthenticateResult").Payload);
}
