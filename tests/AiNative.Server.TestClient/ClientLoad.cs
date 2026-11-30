using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;

namespace AiNative.Server.TestClient;

internal sealed partial class Program
{
    // 每条连接最多有一项业务在途。到期时若上项尚未完成，记为未发送，不顺延下个到达时刻。
    private async Task<object> RunLoadAsync(JsonElement options, CancellationToken stop)
    {
        int planned = options.GetProperty("frames").GetInt32();
        int perSecond = options.GetProperty("perSecond").GetInt32();
        int minimumBytes = options.GetProperty("minimumBytes").GetInt32();
        int readDelayMs = options.GetProperty("readDelayMs").GetInt32();
        string type = options.GetProperty("type").GetString()!;
        if (type is not ("GetRoom" or "Ping") || planned is < 1 or > 1024 || perSecond is < 1 or > 1000 ||
            (double)planned / perSecond > 10 || minimumBytes < 0 || minimumBytes > MultiplayerCodec.MaximumBytes ||
            readDelayMs is < 0 or > 2000)
        { throw new ArgumentException("负载参数超出边界。"); }
        JsonElement payload = options.GetProperty("payload");
        var latencyMs = new List<double>();
        var scheduleToReplyMs = new List<double>();
        var rejected = new Dictionary<string, int>(StringComparer.Ordinal);
        int sent = 0, failed = 0, timedOut = 0, missedSchedule = 0, busy = 0, closed = 0;
        int protocolFailed = 0;
        var clock = Stopwatch.StartNew();
        Task flight = Task.CompletedTask;
        for (int i = 0; i < planned; i++)
        {
            double dueMs = i * 1000.0 / perSecond;
            var remaining = TimeSpan.FromMilliseconds(dueMs) - clock.Elapsed;
            if (remaining > TimeSpan.Zero)
            { await Task.Delay(remaining, stop); }
            stop.ThrowIfCancellationRequested();
            // 调度器唤醒过迟时跳过已过去的槽位，避免瞬时补发一串请求。
            if (clock.Elapsed.TotalMilliseconds >= (i + 1) * 1000.0 / perSecond)
            { missedSchedule++; continue; }
            if (!flight.IsCompleted)
            { busy++; continue; }
            if (_socket == null)
            { closed++; continue; }
            await flight;
            sent++;
            flight = SampleAsync("load-" + i.ToString(CultureInfo.InvariantCulture), dueMs);
        }
        await flight;
        var tail = TimeSpan.FromSeconds((double)planned / perSecond) - clock.Elapsed;
        if (tail > TimeSpan.Zero)
        { await Task.Delay(tail, stop); }
        double elapsedMs = clock.Elapsed.TotalMilliseconds;
        return new
        {
            planned,
            perSecond,
            minimumBytes,
            readDelayMs,
            sent,
            unsent = planned - sent,
            missedSchedule,
            busy,
            closed,
            failed,
            protocolFailed,
            timedOut,
            elapsedMs,
            sentPerSecond = sent * 1000 / elapsedMs,
            successesPerSecond = latencyMs.Count * 1000 / elapsedMs,
            latencyMs,
            scheduleToReplyMs,
            rejected
        };

        async Task SampleAsync(string id, double dueMs)
        {
            long sentAt = Stopwatch.GetTimestamp();
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(TimeSpan.FromSeconds(3));
                await SendAsync(type, id, payload, deadline.Token, minimumBytes);
                if (readDelayMs > 0)
                { await Task.Delay(readDelayMs, deadline.Token); }
                while (true)
                {
                    MultiplayerMessage reply = await ReadMessageAsync(deadline.Token);
                    if (reply.RequestId == null)
                    { continue; }
                    if (reply.RequestId != id)
                    { throw new InvalidDataException("负载回复的请求标识不匹配。"); }
                    if (reply.Type == "Error")
                    {
                        string code = reply.Payload.GetProperty("code").GetString()!;
                        rejected[code] = rejected.GetValueOrDefault(code) + 1;
                    }
                    else
                    {
                        if (reply.Type != (type == "Ping" ? "Pong" : "RoomSnapshot"))
                        { throw new InvalidDataException("负载回复类型不匹配。"); }
                        string field = type == "Ping" ? "nonce" : "match";
                        if (!JsonElement.DeepEquals(payload.GetProperty(field), reply.Payload.GetProperty(field)))
                        { throw new InvalidDataException("负载回复指向其他请求。"); }
                        latencyMs.Add(Stopwatch.GetElapsedTime(sentAt).TotalMilliseconds);
                        scheduleToReplyMs.Add(clock.Elapsed.TotalMilliseconds - dueMs);
                    }
                    return;
                }
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { timedOut++; Disconnect(); }
            catch (InvalidDataException) { protocolFailed++; failed++; Disconnect(); }
            catch (Exception error) when (error is IOException or SocketException) { failed++; Disconnect(); }
        }
    }
}
