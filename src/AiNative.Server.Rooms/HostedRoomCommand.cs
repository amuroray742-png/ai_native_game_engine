using System;
using System.Globalization;
using System.IO;
using AiNative.Hosting;
using AiNative.Server.Lifecycle;
using AiNative.Server.Protocol.Messages;

namespace AiNative.Server.Rooms;

/// <summary>用项目注册的游戏与场景启动 Worker。</summary>
public static class HostedRoomCommand
{
    public static System.Threading.Tasks.Task<int> RunAsync(string[] args, GameRegistry registry) =>
        RoleHostCommand.RunAsync(args, (service, log, options) =>
        {
            var (module, configuration) = registry.ReadScenario(JsonData.Parse(ReadFile(options["--scenario"])));
            if (service.Role != ServerRole.Game || service.GameId != module.Id ||
                service.GameVersion != module.Version.ToString(CultureInfo.InvariantCulture) ||
                service.ConfigurationDigest != JsonData.Hash(configuration))
            {
                throw new ArgumentException("场景与 Worker 的部署配置不一致。");
            }
            ulong seed = ulong.Parse(options["--seed"], NumberStyles.None, CultureInfo.InvariantCulture);
            var settings = options.TryGetValue("--room-settings", out string? path)
                ? RoomOptions.Parse(JsonData.Parse(ReadFile(path))) : new RoomOptions();
            return (local, epoch, lobby, send) =>
                new HostedRoomWorker(local, epoch, lobby, send, service, module, configuration, seed, settings, log);
        }, "--scenario", "--seed", "--room-settings");

    private static byte[] ReadFile(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > 1024 * 1024)
        {
            throw new ArgumentException("场景或房间设置太大或为空。");
        }
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }
}
