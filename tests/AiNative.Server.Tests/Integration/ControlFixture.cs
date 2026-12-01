using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AiNative.Server.Configuration;
using AiNative.Server.Lifecycle;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Serialization;
using AiNative.Server.Tests.Configuration;
using Xunit;
using AiNative.Server.Protocol.Wire;
using AiNative.Server.Tests.Protocol;

namespace AiNative.Server.Tests.Integration;

internal sealed class ControlFixture : TimeProvider
{
    internal readonly ServerPeer Gateway = new("gateway-1", Guid.NewGuid(), ServerRole.Gateway);
    internal readonly ServerPeer Lobby = new("lobby-1", Guid.NewGuid(), ServerRole.Lobby);
    internal readonly ServerPeer Auth = new("auth-1", Guid.NewGuid(), ServerRole.Auth);
    internal readonly ServerPeer Worker = new("worker-1", Guid.NewGuid(), ServerRole.Game);
    internal readonly Guid Epoch = Guid.NewGuid();
    internal readonly DeploymentConfiguration Deployment = DeploymentConfiguration.Parse(JsonSerializer.SerializeToUtf8Bytes(DeploymentConfigurationTests.Sample()));
    internal readonly List<(ServerPeer Peer, string Type, Guid Id, JsonElement Payload)> Sent = new();
    private long _ticks;
    internal void Advance(int seconds) => _ticks += TimeSpan.FromSeconds(seconds).Ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _ticks;
    internal bool Send(ServerPeer peer, Guid id, ServerEnvelope body)
    { Sent.Add((peer, body.BodyCase.ToString(), id, TestWire.Payload(body))); return true; }

    internal void Deliver(ControlRole role, ServerPeer source, string type, object body, Guid? operation = null)
    {
        var target = role is Server.Lobby.LobbyDirectory ? Lobby : Auth;
        var json = JsonSerializer.SerializeToElement(body, JsonSerializerOptions.Web);
        var bytes = ServerCodec.Encode(TestWire.Body(type, json), operation ?? Guid.NewGuid(), source, target, Epoch, Epoch);
        Assert.True(ServerCodec.TryDecode(bytes, new ServerReceiveContext(target, source, Epoch), out var message, out var error), error.ToString());
        role.Handle(message!);
    }
    internal (ServerPeer Peer, string Type, Guid Id, JsonElement Payload) Last(string type) => Sent.Last(m => m.Type == type);
    internal object Connection() => new { gatewayId = Gateway.ServiceId, gatewayBootId = Gateway.BootId, connectionId = Guid.NewGuid(), connectionGeneration = "0" };
    internal static string Code(JsonElement payload) => payload.GetProperty("code").GetString()!;
}
