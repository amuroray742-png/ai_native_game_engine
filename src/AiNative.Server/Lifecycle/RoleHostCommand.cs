using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Server.Configuration;
using AiNative.Server.Diagnostics;
using AiNative.Server.Game;
using AiNative.Server.Protocol.Messages;

namespace AiNative.Server.Lifecycle
{
    public delegate Func<ServerPeer, Guid, ServerPeer, SendWorkerMessage, IGameWorkerService>
        ConfigureGameWorker(ServiceConfiguration service, ServerLog log, IReadOnlyDictionary<string, string> options);

    /// <summary>启动一个角色，并管理其证书、日志、就绪状态和关闭流程。</summary>
    public static class RoleHostCommand
    {
        public static async Task<int> RunAsync(string[] args, ConfigureGameWorker? configureWorker = null, params string[] workerOptions)
        {
            try
            {
                Dictionary<string, string> options = Parse(args, workerOptions);
                string path = Required(options, "--deployment");
                if (new FileInfo(path).Length > 1024 * 1024)
                { throw new ArgumentException("部署清单过大。"); }
                DeploymentConfiguration deployment = DeploymentConfiguration.Parse(await File.ReadAllBytesAsync(path));
                ServiceConfiguration service = deployment.Select(Required(options, "--service"), Required(options, "--role"), configureWorker != null);
                if (options.ContainsKey("--validate"))
                {
                    Console.WriteLine(JsonSerializer.Serialize(new { serviceId = service.ServiceId, role = service.Role.ToString(), validated = true }));
                    return 0;
                }
                string? password = options.TryGetValue("--password-env", out string? variable) ?
                    Environment.GetEnvironmentVariable(variable) ?? throw new ArgumentException("证书密码环境变量未设置。") : null;
                using X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12FromFile(Required(options, "--certificate"), password);
                using var log = ServerLog.Open(service.ServiceId, options);
                var host = new RoleHost(deployment, service, certificate, status => Console.WriteLine(JsonSerializer.Serialize(status)), configureWorker?.Invoke(service, log, options), log);
                using var stop = new CancellationTokenSource();
                ConsoleCancelEventHandler cancel = (_, eventArgs) => { eventArgs.Cancel = true; stop.Cancel(); };
                Console.CancelKeyPress += cancel;
                try
                {
                    Task<RoleStopResult> running = host.RunAsync(stop.Token);
                    // Windows 重定向 stdin 的同步 reader 可能一直等下一行。后台读者不能阻止已排空的角色退出。
                    if (options.ContainsKey("--control-stdin") && !running.IsCompleted)
                    { _ = Task.Run(() => ReadControlsAsync(host, stop)); }
                    RoleStopResult result = await running;
                    stop.Cancel();
                    return result.Clean ? 0 : 1;
                }
                finally { Console.CancelKeyPress -= cancel; }
            }
            catch (Exception error)
            {
                // 不输出输入正文、证书路径、私钥或密码；类型用于定位启动失败类别。
                Console.Error.WriteLine(JsonSerializer.Serialize(new { error = "HostFailed", category = error.GetType().Name }));
                return 2;
            }
        }

        private static async Task ReadControlsAsync(RoleHost host, CancellationTokenSource stop)
        {
            try
            { await ControlAsync(host, stop).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (IOException) { host.BeginDrain(); }
            catch (ObjectDisposedException) { }
        }

        private static async Task ControlAsync(RoleHost host, CancellationTokenSource stop)
        {
            using var metrics = new RoleMeasurementWindow();
            while (!stop.IsCancellationRequested)
            {
                string? command = await Console.In.ReadLineAsync(stop.Token);
                if (command == null || command == "stop")
                { host.BeginDrain(); stop.Cancel(); return; }
                if (metrics.Handle(command, Console.WriteLine))
                { continue; }
                if (command == "drain")
                {
                    if (host.IsGateway)
                    { host.RequestRoomDrain(); continue; }
                    host.BeginDrain();
                    stop.Cancel();
                    return;
                }
                if (command == "quiesce")
                { host.QuiesceLobby(); }
                if (command == "status")
                {
                    RoleState state = host.State;
                    Console.WriteLine(JsonSerializer.Serialize(new { state = state.ToString(), ready = state == RoleState.Ready }));
                }
            }
        }

        private static string Required(Dictionary<string, string> options, string key) =>
            options.TryGetValue(key, out string? value) ? value : throw new ArgumentException("缺少必要参数。");

        private static Dictionary<string, string> Parse(string[] args, string[] workerOptions)
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int index = 0; index < args.Length; index++)
            {
                string key = args[index];
                bool flag = key == "--validate" || key == "--control-stdin";
                if (!flag && key != "--deployment" && key != "--service" && key != "--role" && key != "--certificate" && key != "--password-env" && key != "--log-dir" && key != "--log-level" && Array.IndexOf(workerOptions, key) < 0)
                { throw new ArgumentException("未知参数。"); }
                string value = flag ? "true" : ++index < args.Length ? args[index] : throw new ArgumentException("参数缺少值。");
                if (!options.TryAdd(key, value))
                { throw new ArgumentException("重复参数。"); }
            }
            return options;
        }
    }
}
