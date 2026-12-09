using System.Text.Json;
using AiNative.Hosting;
using AiNative.PhysicsSandbox.Hosting;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;

namespace AiNative.PhysicsSandbox.Server;

public sealed class SandboxRoomSettings
{
    public static SandboxRoomSettings Default { get; } = new(400, new ArenaRules());
    public int PushRewindSteps { get; }
    public ArenaRules Arena { get; }

    private SandboxRoomSettings(int milliseconds, ArenaRules arena)
    {
        JsonData.Require(milliseconds >= 0 && milliseconds <= SandboxWire.MaximumPushRewindSteps * 1000 / PhysicsSandboxModule.TicksPerSecond,
            "InvalidPushRewindWindow", "$.pushRewindMilliseconds");
        PushRewindSteps = milliseconds * PhysicsSandboxModule.TicksPerSecond / 1000;
        Arena = arena;
    }

    public static SandboxRoomSettings Read(JsonElement settings)
    {
        const string field = "pushRewindMilliseconds";
        var arena = Default.Arena;
        if (settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty("drops", out var drops))
        {
            ProtocolJson.Object(settings, "$", field, "drops");
            ProtocolJson.Object(drops, "$.drops", "intervalSeconds", "maxPerBatch", "maxOnField");
            int seconds = ProtocolJson.Int32(drops.GetProperty("intervalSeconds"), "$.drops.intervalSeconds");
            JsonData.Require(seconds > 0 && seconds <= int.MaxValue / PhysicsSandboxModule.TicksPerSecond,
                "InvalidDropInterval", "$.drops.intervalSeconds");
            int batch = ProtocolJson.Int32(drops.GetProperty("maxPerBatch"), "$.drops.maxPerBatch");
            int limit = ProtocolJson.Int32(drops.GetProperty("maxOnField"), "$.drops.maxOnField");
            arena = new ArenaRules(seconds * PhysicsSandboxModule.TicksPerSecond, batch, limit);
        }
        else
        { ProtocolJson.Object(settings, "$", field); }
        return new SandboxRoomSettings(ProtocolJson.Int32(settings.GetProperty(field), "$." + field), arena);
    }
}
