using System;
using System.Text.Json;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;

namespace AiNative.Server.Lifecycle;

/// <summary>Auth 和 Lobby 的消息处理器只在所属串行执行器内调用。发送只入队。</summary>
internal abstract class ControlRole(SendWorkerMessage send, TimeProvider clock, Action retire)
{
    protected TimeProvider Clock { get; } = clock;
    protected Action Retire { get; } = retire;
    protected bool Elapsed(long start, int seconds) => Clock.GetElapsedTime(start) >= TimeSpan.FromSeconds(seconds);
    protected bool Send(ServerPeer peer, string type, Guid operation, object payload) =>
        send(peer, type, operation, JsonSerializer.SerializeToElement(payload, JsonSerializerOptions.Web));
    internal abstract void Handle(ServerMessage message);
    internal abstract void Maintain();
    internal virtual void Connected(ServerPeer peer) { }
    internal virtual void Disconnected(ServerPeer peer) { }
}
