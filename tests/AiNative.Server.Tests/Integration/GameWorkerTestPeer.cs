using System;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Serialization;
using AiNative.Server.Tests.Protocol;
using AiNative.Server.Transport;
using Xunit;

namespace AiNative.Server.Tests.Integration;

internal sealed class GameWorkerTestPeer : IDisposable
{
    private readonly AuthenticatedServerStream _tls;
    private readonly FramedStream _frames;
    private readonly Guid _epoch;
    private readonly CancellationToken _deadline;

    internal GameWorkerTestPeer(AuthenticatedServerStream tls, ServerPeer local, Guid epoch, CancellationToken deadline)
    {
        _tls = tls;
        Local = local;
        _epoch = epoch;
        _deadline = deadline;
        _frames = new FramedStream(tls.Stream, ServerCodec.MaximumBytes,
            new FrameBudget(1, ServerCodec.MaximumBytes), new FrameBudget(1, ServerCodec.MaximumBytes));
    }

    internal ServerPeer Local { get; }
    internal ServerPeer Worker => _tls.Remote.Peer;
    internal static ServerCertificateIdentity Identity(string name, ServerRole role, X509Certificate2 certificate) =>
        new(name, role, certificate.GetCertHashString(HashAlgorithmName.SHA256));

    internal static async Task<GameWorkerTestPeer> ConnectAsync(int port, ServerPeer local, Guid epoch,
        X509Certificate2 certificate, ServerCertificateIdentity worker, CancellationToken deadline)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(System.Net.IPAddress.Loopback, port, deadline);
            var tls = await AuthenticatedServerStream.ConnectAsync(client.GetStream(), certificate, new ServerHello(local, epoch),
                worker, TimeSpan.FromSeconds(5), deadline);
            Assert.Equal(epoch, tls.Remote.ControlEpoch);
            return new GameWorkerTestPeer(tls, local, epoch, deadline);
        }
        catch { client.Dispose(); throw; }
    }

    internal async Task<Guid> Send(string type, object payload, Guid? operation = null)
    {
        Guid id = operation ?? Guid.NewGuid();
        byte[] bytes = ServerCodec.Encode(TestWire.Body(type, JsonSerializer.SerializeToElement(payload)), id, Local, Worker, _epoch, _epoch);
        await _frames.WriteAsync(bytes, _deadline);
        return id;
    }

    internal sealed record Reply(string Type, Guid OperationId, JsonElement Payload);

    internal async Task<Reply> Receive(string type, string? alternateType = null)
    {
        while (true)
        {
            using var frame = Assert.IsType<ReceivedFrame>(await _frames.ReadAsync(_deadline));
            Assert.True(ServerCodec.TryDecode(frame.Body, new ServerReceiveContext(Local, Worker, _epoch),
                out var message, out var error), error.ToString());
            if (message!.Type == type || message.Type == alternateType)
            { return new Reply(message.Type, message.OperationId, TestWire.Payload(message.Envelope)); }
            if (message.Type == "LinkPing")
            {
                await Send("LinkPong", TestWire.Payload(message.Envelope), message.OperationId);
                continue;
            }
            if (message.Type == "ControlHeartbeat")
            {
                await Send("ControlHeartbeatResult", TestWire.Payload(message.Envelope), message.OperationId);
                continue;
            }
            Assert.Equal("CapacityReport", message.Type);
        }
    }

    internal async Task<JsonElement> Exchange(string request, object payload, string response, Guid? operation = null)
    {
        Guid id = await Send(request, payload, operation);
        var reply = await Receive(response);
        Assert.Equal(id, reply.OperationId);
        return reply.Payload;
    }

    internal async Task<JsonElement> ClientMessage(string type, JsonElement connection, JsonElement route)
    {
        while (true)
        {
            var envelope = await Receive("RoomEnvelope");
            Assert.True(JsonElement.DeepEquals(route, envelope.Payload.GetProperty("route")));
            Assert.True(JsonElement.DeepEquals(connection, envelope.Payload.GetProperty("connection")));
            JsonElement message = envelope.Payload.GetProperty("message");
            string? actual = message.GetProperty("type").GetString();
            if (actual == type)
            { return message; }
            Assert.Equal("RoomStatus", actual);
        }
    }

    public void Dispose() => _tls.Dispose();
}
