using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.GridGame.Hosting;
using AiNative.GridGame.Server;
using AiNative.Headless;
using AiNative.Hosting;
using AiNative.Physics.Jolt;
using AiNative.PhysicsSandbox.Hosting;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.PhysicsSandbox.Server;
using AiNative.Server.Configuration;
using AiNative.Server.Diagnostics;
using AiNative.Server.Lifecycle;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Rooms;
using Google.Protobuf;

namespace AiNative.Examples.GameServer
{
    internal static class Program
    {
        private static async Task<int> Main(string[] args)
        {
            try
            {
                var physics = new ArenaModule(new JoltWorldFactory(), "ainative_jolt");
                var registry = new GameRegistry(new GridGameModule(), physics);
                if (args.Length > 0 && args[0] is "replay" or "compare")
                {
                    return new CliRunner(registry, WorkerEnvironment).Run(args, Console.Out, Console.Error);
                }
                var options = Parse(args);
                if (options["--role"] != "game" || !ulong.TryParse(options["--seed"], NumberStyles.None, CultureInfo.InvariantCulture, out ulong seed))
                { throw new ArgumentException("需要 game 角色与服务器提供的无符号 64 位种子。"); }
                DeploymentConfiguration deployment = DeploymentConfiguration.Parse(ReadFile(options["--deployment"]));
                ServiceConfiguration service = deployment.Services.Single(item => item.ServiceId == options["--service"] && item.Role == ServerRole.Game);
                var (module, configuration) = registry.ReadScenario(JsonData.Parse(ReadFile(options["--scenario"])));
                // 联机房间契约与 CLI 存档格式各自维护版本。
                string roomVersion = module == physics ? SandboxWire.MatchVersion : module.Version.ToString(CultureInfo.InvariantCulture);
                if (module.Id != service.GameId || roomVersion != service.GameVersion ||
                    JsonData.Hash(configuration) != service.ConfigurationDigest)
                { throw new ArgumentException("服务器场景与部署游戏身份、版本或配置摘要不匹配。"); }

                Func<SandboxRoomSettings> readSettings = () => SandboxRoomSettings.Default;
                int physicsWorkers = 0;
                if (module == physics)
                {
                    var arenaRules = ArenaModule.ReadRules(configuration);
                    physicsWorkers = ArenaModule.ReadWorkerThreads(configuration);
                    var settings = new SandboxRoomSettings(arenaRules);
                    readSettings = () => settings;
                    if (options.TryGetValue("--room-settings", out string? settingsPath))
                    {
                        readSettings = () => SandboxRoomSettings.Read(JsonData.Parse(ReadFile(settingsPath)), arenaRules);
                        _ = readSettings();
                    }
                    // 在 Lobby 为该 Worker 分配玩家前就检查原生桥接是否缺失。
                    _ = JoltWorldFactory.ActiveWorldCount;
                }
                else if (options.ContainsKey("--room-settings"))
                { throw new ArgumentException("--room-settings is only supported for physics-sandbox."); }

                string? password = options.TryGetValue("--password-env", out string? variable) ?
                    Environment.GetEnvironmentVariable(variable) ?? throw new ArgumentException("证书密码环境变量未设置。") : null;
                using X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12FromFile(options["--certificate"], password);
                RoomEvidenceWriter? evidence = null;
                using var arenaTrace = options.TryGetValue("--arena-benchmark-file", out string? arenaPath)
                    ? TextWriter.Synchronized(new StreamWriter(File.Open(arenaPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))) : null;
                arenaTrace?.WriteLine("room,tick,seat,x,y,z,replayed,contactStartedWithSeats");
                using var log = ServerLog.Open(service.ServiceId, options);
                var host = new RoleHost(deployment, service, certificate, status => Console.WriteLine(JsonSerializer.Serialize(status)),
                    (local, epoch, lobby, send) =>
                    {
                        if (module == physics)
                        {
                            RoomInput ReadCommand(ServerMessage message)
                            {
                                var command = SandboxWire.ReadCommand(message.Envelope.RelayCommand.Command);
                                return RoomInput.FromPayload(message, command.ToByteString(), command.HasButtons,
                                    startsMatch: command.Generation == 1 && command.Action == AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action.StartMatch);
                            }
                            return RoomWorkerService.CreateRealtimeMatch(local, epoch, lobby, send, service,
                                readSettings, (settings, seats, roomId) =>
                                {
                                    if (arenaTrace != null)
                                    {
                                        return new ArenaRoomGame(new JoltWorldFactory(), seats, seed, settings, (world, replayed) =>
                                        {
                                            var bodies = world.Bodies;
                                            var players = world.Players;
                                            foreach (var player in players)
                                            {
                                                if (player.BodyId == 0)
                                                { continue; }
                                                int starts = 0;
                                                foreach (var contact in world.LastStepContacts)
                                                {
                                                    if (!contact.Started)
                                                    {
                                                        continue;
                                                    }

                                                    ulong other = contact.First == player.BodyId ? contact.Second :
                                                        contact.Second == player.BodyId ? contact.First : 0;
                                                    if (other == 0)
                                                    {
                                                        continue;
                                                    }

                                                    foreach (var peer in players)
                                                    {
                                                        if (peer.BodyId == other)
                                                        {
                                                            starts |= 1 << peer.Seat;
                                                        }
                                                    }
                                                }
                                                var p = bodies.First(b => b.Id == player.BodyId).Position;
                                                arenaTrace.WriteLine(FormattableString.Invariant(
                                                    $"{roomId},{world.Tick},{player.Seat},{p.X:R},{p.Y:R},{p.Z:R},{replayed},{starts}"));
                                            }
                                        }, physicsWorkers);
                                    }
                                    byte[] id = roomId.ToByteArray();
                                    ulong roomSeed = seed ^ BinaryPrimitives.ReadUInt64LittleEndian(id) ^
                                        BinaryPrimitives.ReadUInt64LittleEndian(id.AsSpan(8));
                                    return new ArenaRoomGame(new JoltWorldFactory(), seats, roomSeed, settings, workerThreads: physicsWorkers);
                                }, ReadCommand,
                                physics.Timing.TicksPerSecond, snapshotIntervalTicks: 3, log);
                        }
                        GridRoomTraceOptions? trace = options.TryGetValue("--evidence-dir", out string? path)
                            ? new GridRoomTraceOptions(WorkerEnvironment(module), evidence = new RoomEvidenceWriter(path)) : null;
                        return new GridWorkerService(local, epoch, lobby, send, service, configuration, seed, trace, log);
                    }, log);
                using var stop = new CancellationTokenSource();
                ConsoleCancelEventHandler cancel = (_, eventArgs) => { eventArgs.Cancel = true; stop.Cancel(); };
                Console.CancelKeyPress += cancel;
                try
                {
                    Task<RoleStopResult> running = host.RunAsync(stop.Token);
                    if (options.ContainsKey("--control-stdin"))
                    {
                        // Console.In 在某些平台使用同步读取。独立后台读取不能阻塞控制链路丢失后的进程退出。
                        _ = Task.Run(() => ReadControl(host, stop));
                    }
                    RoleStopResult result = await running;
                    if (evidence?.IncompleteCount > 0)
                    {
                        Console.Error.WriteLine(JsonSerializer.Serialize(new { error = "EvidenceIncomplete", count = evidence.IncompleteCount }));
                        return 1;
                    }
                    return result.Clean ? 0 : 1;
                }
                finally { Console.CancelKeyPress -= cancel; }
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(JsonSerializer.Serialize(new { error = "GameServerFailed", category = error.GetType().Name }));
                return 2;
            }
        }

        private static HostEnvironment WorkerEnvironment(IGameModule module) =>
            BuildEnvironment.Current(module, typeof(GridWorkerService).Assembly, typeof(RoleHost).Assembly,
                typeof(ServerPeer).Assembly, typeof(AiNative.Multiplayer.Protocol.Serialization.MultiplayerCodec).Assembly);

        private static byte[] ReadFile(string path)
        {
            using var file = File.OpenRead(path);
            if (file.Length is <= 0 or > 1024 * 1024)
            { throw new ArgumentException("清单或场景大小无效。"); }
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            return bytes;
        }

        private static void ReadControl(RoleHost host, CancellationTokenSource stop)
        {
            using var metrics = new RoleMeasurementWindow();
            while (!stop.IsCancellationRequested)
            {
                string? command = Console.ReadLine();
                if (command == null || command == "stop")
                { host.BeginDrain(); return; }
                if (metrics.Handle(command, Console.WriteLine))
                { continue; }
                if (command == "drain")
                { host.RequestRoomDrain(); }
                if (command == "status")
                {
                    RoleState state = host.State;
                    Console.WriteLine(JsonSerializer.Serialize(new { state = state.ToString(), ready = state == RoleState.Ready }));
                }
            }
        }

        private static Dictionary<string, string> Parse(string[] args)
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int index = 0; index < args.Length; index++)
            {
                string key = args[index];
                string value = "true";
                if (key != "--control-stdin")
                {
                    if (key is not ("--deployment" or "--service" or "--role" or "--scenario" or "--seed" or "--room-settings" or "--certificate" or "--password-env" or "--evidence-dir" or "--arena-benchmark-file" or "--log-dir" or "--log-level"))
                    { throw new ArgumentException("未知参数。"); }
                    index++;
                    if (index == args.Length)
                    { throw new ArgumentException("参数缺少值。"); }
                    value = args[index];
                }
                if (!options.TryAdd(key, value))
                { throw new ArgumentException("参数重复。"); }
            }
            return options;
        }
    }
}
