using System;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Server.Tests.Integration;
using AiNative.Server.Transport;
using Xunit;

namespace AiNative.Server.Tests.Performance;

[Collection("Server performance")]
public sealed class LoadFailureTests
{
    [Theory]
    [InlineData("invalid-json")]
    [InlineData("wrong-id")]
    [InlineData("wrong-type")]
    [InlineData("wrong-nonce")]
    public async Task ProtocolFailureCountsTheSentSlotAndRetainsRemainingSlots(string fault)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var client = new GatewayTestClientProcess(HostProcessTests.Root(), deadline.Token);
        await client.ConnectAsync(((IPEndPoint)listener.LocalEndpoint).Port);
        using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
        var wire = new FramedStream(peer.GetStream(), MultiplayerCodec.MaximumBytes,
            new FrameBudget(1, MultiplayerCodec.MaximumBytes), new FrameBudget(1, MultiplayerCodec.MaximumBytes));
        Task<JsonElement> load = client.LoadAsync("Ping", new { nonce = "1" }, 3, 3, 256);
        using var frame = await wire.ReadAsync(deadline.Token);
        Assert.NotNull(frame);
        Assert.True(MultiplayerCodec.TryDecode(frame.Body, MessageDirection.ClientToServer, out var request, out _));
        string? id = request!.RequestId;
        var response = fault switch
        {
            "invalid-json" => "{"u8.ToArray(),
            "wrong-id" => Encode("Pong", id + "-old", new { nonce = "1" }),
            "wrong-type" => Encode("RoomLeft", id, new { match = new { controlEpoch = Guid.NewGuid(), roomId = Guid.NewGuid() } }),
            "wrong-nonce" => Encode("Pong", id, new { nonce = "2" }),
            _ => throw new ArgumentException("未知测试输入。")
        };
        await wire.WriteAsync(response, deadline.Token);
        JsonElement stream = await load;
        Assert.Equal(3, stream.GetProperty("planned").GetInt32());
        Assert.Equal(1, stream.GetProperty("sent").GetInt32());
        Assert.Equal(1, stream.GetProperty("failed").GetInt32());
        Assert.Equal(1, stream.GetProperty("protocolFailed").GetInt32());
        Assert.Equal(2, stream.GetProperty("unsent").GetInt32());
        Assert.Equal(0, stream.GetProperty("timedOut").GetInt32());
        Assert.Empty(stream.GetProperty("latencyMs").EnumerateArray());

        static byte[] Encode(string type, string? requestId, object payload) =>
            MultiplayerCodec.Encode(type, requestId, JsonSerializer.SerializeToElement(payload), MessageDirection.ServerToClient);
    }
}
