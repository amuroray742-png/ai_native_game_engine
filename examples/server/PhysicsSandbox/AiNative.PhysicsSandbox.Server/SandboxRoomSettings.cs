using System.Text.Json;
using AiNative.Hosting;

namespace AiNative.PhysicsSandbox.Server;

public sealed class SandboxRoomSettings
{
    public static SandboxRoomSettings Default { get; } = new(new ArenaRules());
    public int RewindSteps { get; }
    public ArenaRules Arena { get; }

    public SandboxRoomSettings(ArenaRules arena, int milliseconds = 400)
    {
        JsonData.Require(milliseconds >= 0 && milliseconds <= 1000,
            "InvalidPushRewindWindow", "$.pushRewindMilliseconds");
        RewindSteps = milliseconds * ArenaRules.TicksPerSecond / 1000;
        Arena = arena;
    }

    public static SandboxRoomSettings Read(JsonElement settings, ArenaRules? scenarioRules = null)
    {
        const string field = "pushRewindMilliseconds";
        var arena = scenarioRules ?? Default.Arena;
        if (settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty("drops", out var drops))
        {
            ProtocolJson.Object(settings, "$", field, "drops");
            ProtocolJson.Object(drops, "$.drops", "intervalSeconds", "maxPerBatch", "maxOnField");
            int seconds = ProtocolJson.Int32(drops.GetProperty("intervalSeconds"), "$.drops.intervalSeconds");
            JsonData.Require(seconds > 0 && seconds <= int.MaxValue / ArenaRules.TicksPerSecond,
                "InvalidDropInterval", "$.drops.intervalSeconds");
            int batch = ProtocolJson.Int32(drops.GetProperty("maxPerBatch"), "$.drops.maxPerBatch");
            int limit = ProtocolJson.Int32(drops.GetProperty("maxOnField"), "$.drops.maxOnField");
            arena = new ArenaRules(seconds * ArenaRules.TicksPerSecond, batch, limit);
        }
        else
        { ProtocolJson.Object(settings, "$", field); }
        return new SandboxRoomSettings(arena, ProtocolJson.Int32(settings.GetProperty(field), "$." + field));
    }
}
