using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AiNative.Server.Tests.Integration;

/// <summary>夹具只驱动子进程的标准输入输出，登录凭证从不离开该子进程。</summary>
internal sealed class GatewayTestClientProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly CancellationToken _deadline;
    private readonly Task<string> _stderr;

    internal GatewayTestClientProcess(string root, CancellationToken deadline)
    {
        _deadline = deadline;
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string dll = Path.Combine(root, "tests", "AiNative.Server.TestClient", "bin", configuration, "net10.0", "AiNative.Server.TestClient.dll");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(dll);
        _process = Process.Start(start)!;
        _stderr = _process.StandardError.ReadToEndAsync();
    }

    internal Task<JsonElement> LoadAsync(string type, object payload, int frames, int perSecond, int minimumBytes, int readDelayMs = 0) =>
        ExecuteAsync(new { op = "load", type, payload, frames, perSecond, minimumBytes, readDelayMs });

    internal Task DisconnectAsync() => ExecuteAsync(new { op = "disconnect" });
    internal Task ConnectAsync(int port) => ExecuteAsync(new { op = "connect", host = "127.0.0.1", port });
    internal Task HelloAsync(string requestId, bool resume) => ExecuteAsync(new { op = "hello", requestId, resume });
    internal Task SendAsync(string type, string requestId, object payload) => ExecuteAsync(new { op = "send", type, requestId, payload });

    internal async Task<JsonElement> ReconnectAsync(int port, string requestId, Action<int>? onRetry = null)
    {
        // TCP 转发端口恢复先于内部 TLS 重新完成；等待可接纳的新代次，拒绝其他业务错误。
        using var reconnect = CancellationTokenSource.CreateLinkedTokenSource(_deadline);
        reconnect.CancelAfter(TimeSpan.FromSeconds(10));
        int backoffMs = 250;
        while (true)
        {
            JsonElement reply;
            try
            {
                await ExecuteAsync(new { op = "connect", host = "127.0.0.1", port }, reconnect.Token);
                await ExecuteAsync(new { op = "hello", requestId, resume = true }, reconnect.Token);
                reply = await ExecuteAsync(new { op = "receive" }, reconnect.Token);
            }
            catch (IOException) when (!reconnect.IsCancellationRequested)
            {
                await BackOffAsync();
                continue;
            }
            Assert.Equal(requestId, reply.GetProperty("requestId").GetString());
            JsonElement payload = reply.GetProperty("payload");
            if (reply.GetProperty("type").GetString() == "Welcome")
            { return payload; }
            Assert.Equal("Error", reply.GetProperty("type").GetString());
            Assert.Contains(payload.GetProperty("code").GetString(), new[] { "ServiceUnavailable", "ControlUnavailable", "Busy", "StaleConnection" });
            await BackOffAsync();
        }

        async Task BackOffAsync()
        {
            int delayMs = Random.Shared.Next(1, backoffMs + 1);
            onRetry?.Invoke(delayMs);
            await Task.Delay(delayMs, reconnect.Token);
            backoffMs = Math.Min(5000, 2 * backoffMs);
        }
    }

    internal async Task<JsonElement> WaitAsync(string type, string? requestId = null, string? status = null) =>
        (await WaitForMessageAsync(type, requestId, status)).GetProperty("payload");

    internal Task<JsonElement> WaitResponseAsync(string requestId) => WaitForMessageAsync(null, requestId, null);

    private async Task<JsonElement> WaitForMessageAsync(string? type, string? requestId, string? status)
    {
        while (true)
        {
            JsonElement message = await ExecuteAsync(new { op = "receive" });
            string actual = message.GetProperty("type").GetString()!;
            string? id = message.GetProperty("requestId").GetString();
            JsonElement payload = message.GetProperty("payload");
            if ((type == null || actual == type) && requestId == id &&
                (status == null || payload.GetProperty("status").GetString() == status))
            { return message; }
            if (actual == "Error")
            { throw new InvalidDataException($"请求 {id} 得到 {payload.GetProperty("code").GetString()}，期望 {type}。"); }
            // 按请求 ID 核对回复，允许状态推送插队。
            Assert.Null(id);
            Assert.Contains(actual, new[] { "RoomSnapshot", "RoomStatus", "StateUpdate", "ServiceStatus" });
        }
    }

    private Task<JsonElement> ExecuteAsync(object operation) => ExecuteAsync(operation, _deadline);

    private async Task<JsonElement> ExecuteAsync(object operation, CancellationToken stop)
    {
        await _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(operation).AsMemory(), stop);
        string line = await _process.StandardOutput.ReadLineAsync(stop) ?? throw new EndOfStreamException("TestClient 提前退出。");
        using var json = JsonDocument.Parse(line);
        JsonElement root = json.RootElement;
        if (!root.GetProperty("ok").GetBoolean())
        { throw new IOException($"TestClient 操作失败：{root.GetProperty("error").GetString()}"); }
        return root.GetProperty("message").Clone();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _process.StandardInput.Close();
            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(0, _process.ExitCode);
            Assert.Empty(await _stderr);
        }
        finally
        {
            if (!_process.HasExited)
            { _process.Kill(true); await _process.WaitForExitAsync(); }
            _process.Dispose();
        }
    }
}
