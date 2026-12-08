using System.Text.Json;
using AiNative.Hosting;
using AiNative.PhysicsSandbox.Hosting;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;

namespace AiNative.PhysicsSandbox.Server;

public sealed class SandboxRoomSettings
{
    public static SandboxRoomSettings Default { get; } = new(400);
    public int PushRewindSteps { get; }

    private SandboxRoomSettings(int milliseconds)
    {
        JsonData.Require(milliseconds >= 0 && milliseconds <= SandboxWire.MaximumPushRewindSteps * 1000 / PhysicsSandboxModule.TicksPerSecond,
            "InvalidPushRewindWindow", "$.pushRewindMilliseconds");
        PushRewindSteps = milliseconds * PhysicsSandboxModule.TicksPerSecond / 1000;
    }

    public static SandboxRoomSettings Read(JsonElement settings)
    {
        const string field = "pushRewindMilliseconds";
        ProtocolJson.Object(settings, "$", field);
        return new SandboxRoomSettings(ProtocolJson.Int32(settings.GetProperty(field), "$." + field));
    }
}
