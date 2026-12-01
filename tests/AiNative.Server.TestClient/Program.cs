using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Hosting;

namespace AiNative.Server.TestClient;

/// <summary>一行 JSON 对应一次操作。恢复凭证只保存在进程内存，断开 TCP 后可继续使用。</summary>
internal sealed partial class Program : IDisposable
{
    private TcpClient? _socket;
    private string? _resumeToken;

    private static async Task<int> Main()
    {
        using var client = new Program();
        while (await Console.In.ReadLineAsync() is string line)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(line);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                object? message = await client.ExecuteAsync(document.RootElement, deadline.Token);
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { ok = true, message }));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or SocketException or OperationCanceledException or
                JsonException or ProtocolException or ArgumentException or InvalidOperationException or FormatException or System.Collections.Generic.KeyNotFoundException)
            {
                // 不输出异常文本或原始消息，避免凭证出现在错误输出。流的半帧状态不能用于下一次操作。
                client.Disconnect();
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { ok = false, error = error.GetType().Name }));
            }
        }
        return 0;
    }

    private async Task<object?> ExecuteAsync(JsonElement request, CancellationToken stop)
    {
        switch (request.GetProperty("op").GetString())
        {
            case "connect":
                Disconnect();
                _socket = new TcpClient { NoDelay = true };
                await _socket.ConnectAsync(request.GetProperty("host").GetString()!, request.GetProperty("port").GetInt32(), stop);
                break;
            case "disconnect":
                Disconnect();
                break;
            case "hello":
                bool resume = request.GetProperty("resume").GetBoolean();
                if (resume && _resumeToken == null)
                { throw new InvalidOperationException("尚无恢复凭证。"); }
                await SendAsync(new ClientEnvelope
                {
                    ProtocolVersion = MultiplayerCodec.Version,
                    RequestId = request.GetProperty("requestId").GetString()!,
                    Hello = resume ? new Hello { ResumeToken = _resumeToken } : new Hello { ResumeTokenNull = true }
                }, stop);
                break;
            case "send":
                await SendAsync(ClientWireJson.ReadRequest(request.GetProperty("type").GetString()!,
                    request.GetProperty("requestId").GetString()!, request.GetProperty("payload")), stop);
                break;
            case "load":
                return await RunLoadAsync(request, stop);
            case "receive":
                return await ReceiveAsync(stop);
            default:
                throw new ArgumentException("未知测试操作。");
        }
        return null;
    }

    private NetworkStream Stream => (_socket ?? throw new InvalidOperationException("尚未连接。")).GetStream();

    private async Task<int> SendAsync(ClientEnvelope request, CancellationToken stop)
    {
        byte[] body = MultiplayerCodec.Encode(request, MessageDirection.ClientToServer);
        byte[] header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(header, body.Length);
        await Stream.WriteAsync(header, stop);
        await Stream.WriteAsync(body, stop);
        return header.Length + body.Length;
    }

    private async Task<ClientEnvelope> ReadMessageAsync(CancellationToken stop)
    {
        byte[] header = new byte[sizeof(int)];
        while (true)
        {
            await Stream.ReadExactlyAsync(header, stop);
            int size = BinaryPrimitives.ReadInt32BigEndian(header);
            if (size <= 0 || size > MultiplayerCodec.MaximumBytes)
            { throw new InvalidDataException("客户端帧长度无效。"); }
            byte[] body = new byte[size];
            await Stream.ReadExactlyAsync(body, stop);
            if (!MultiplayerCodec.TryDecode(body, MessageDirection.ServerToClient, out var reply, out _) || reply == null)
            { throw new InvalidDataException("服务端消息无效。"); }
            if (reply.Ping != null)
            {
                await SendAsync(new ClientEnvelope
                {
                    ProtocolVersion = MultiplayerCodec.Version,
                    RequestId = reply.HasRequestId ? reply.RequestId : "heartbeat",
                    Pong = reply.Ping
                }, stop);
                continue;
            }
            return reply;
        }
    }

    private async Task<object> ReceiveAsync(CancellationToken stop)
    {
        ClientEnvelope reply = await ReadMessageAsync(stop);
        var payload = JsonObject.Create(ClientWireJson.WriteReply(reply))!;
        if (reply.Welcome != null)
        {
            _resumeToken = reply.Welcome.ResumeToken;
            payload.Remove("resumeToken");
        }
        return new { type = reply.BodyCase.ToString(), requestId = reply.HasRequestId ? reply.RequestId : null, payload };
    }

    private void Disconnect()
    {
        _socket?.Dispose();
        _socket = null;
    }

    public void Dispose() => Disconnect();
}
