using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AiNative.GridGame.Hosting;
using AiNative.Hosting;
using AiNative.Server.Tests.Configuration;
using AiNative.Server.Tests.Transport;
using Xunit;

namespace AiNative.Server.Tests.Integration;

/// <summary>每次验收独占临时证书和端口。只给 Gateway 1 替换 Worker 1 的 TCP 目的端口。</summary>
internal sealed partial class GatewayProcessCluster : IAsyncDisposable
{
    private sealed record Child(string Name, Process Process)
    {
        private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _openedLinks = new();
        internal TaskCompletionSource LinkTo(Guid peerBoot) =>
            _openedLinks.GetOrAdd(peerBoot, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        internal void ObserveLink(JsonElement status)
        {
            if (status.TryGetProperty("Peer", out var peer) && status.GetProperty("Event").GetString() == "server-link-opened")
            { LinkTo(peer.GetProperty("BootId").GetGuid()).TrySetResult(); }
        }

        internal readonly System.Threading.Channels.Channel<JsonElement> Metrics = System.Threading.Channels.Channel.CreateBounded<JsonElement>(2);
        internal Task Drain { get; set; } = Task.CompletedTask;
        internal TaskCompletionSource Unavailable { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private readonly JsonObject _config = DeploymentConfigurationTests.Sample();
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ainative-gateways-");
    private readonly List<Child> _children = new();
    private readonly Dictionary<string, Socket> _ports = new();
    private readonly CancellationToken _deadline;
    private GatewayTestRelay? _workerLink;
    private GatewayTestRelay? _clientLink;
    internal GatewayTestRelay? LobbyLink { get; private set; }
    private readonly Dictionary<string, Guid> _boots = new();
    // Worker 只主动连接 Lobby；Auth 和 Gateway 启动时都需要连接 Worker。
    private static readonly string[] StartOrder = { "lobby-1", "worker-1", "worker-2", "auth-1", "gateway-1", "gateway-2" };

    internal string Root { get; } = HostProcessTests.Root();
    internal GatewayTestRelay WorkerLink => _workerLink!;
    internal GatewayTestRelay ClientLink => _clientLink!;
    private JsonArray Services => _config["services"]!.AsArray();

    internal GatewayProcessCluster(CancellationToken deadline) => _deadline = deadline;

    internal async Task StartAsync(int? workerRoomThreads = null, bool proxyWorkerControl = false)
    {
        string scenario = Path.Combine(Root, "examples", "data", "grid.scenario.json");
        var registry = new GameRegistry(new GridGameModule());
        string digest = JsonData.Hash(registry.ReadScenario(JsonData.Parse(await File.ReadAllBytesAsync(scenario, _deadline))).Configuration);
        foreach (var item in Services)
        {
            var service = item!.AsObject();
            string name = service["serviceId"]!.GetValue<string>();
            using var certificate = AuthenticatedServerStreamTests.Certificate(name);
            service["certificateSha256"] = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            await File.WriteAllBytesAsync(Certificate(name), certificate.Export(X509ContentType.Pkcs12), _deadline);
            // 只预留地址。提前 Listen 会让其他角色连接到占位端口并等待无人响应的 TLS 握手。
            var port = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
            _ports.Add(name, port);
            port.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            string field = service["role"]!.GetValue<string>() == "gateway" ? "clientPort" : "internalPort";
            service[field] = ((IPEndPoint)port.LocalEndPoint!).Port;
            if (service["role"]!.GetValue<string>() == "game")
            {
                service["gameId"] = "grid-game";
                service["configurationDigest"] = digest;
                if (workerRoomThreads.HasValue)
                { service["budgets"] = new JsonObject { ["maxRoomThreads"] = workerRoomThreads.Value }; }
            }
        }
        await File.WriteAllTextAsync(Deployment(false), _config.ToJsonString(), _deadline);
        var gatewayConfig = _config.DeepClone();
        _workerLink = new GatewayTestRelay(Port("worker-1"));
        _clientLink = new GatewayTestRelay(Port("gateway-1"));
        gatewayConfig["services"]!.AsArray().Single(s => s!["serviceId"]!.GetValue<string>() == "worker-1")!["internalPort"] = _workerLink.Port;
        await File.WriteAllTextAsync(Deployment(true), gatewayConfig.ToJsonString(), _deadline);
        if (proxyWorkerControl)
        {
            LobbyLink = new GatewayTestRelay(Port("lobby-1"));
            var workerConfig = _config.DeepClone();
            workerConfig["services"]!.AsArray().Single(s => s!["serviceId"]!.GetValue<string>() == "lobby-1")!["internalPort"] = LobbyLink.Port;
            await File.WriteAllTextAsync(Path.Combine(_directory.FullName, "worker-one.json"), workerConfig.ToJsonString(), _deadline);
        }
        foreach (string name in StartOrder)
        { await StartRoleAsync(name); }
        // Gateway Ready 只要求任一可分配 Worker。测试的首个房间可能由另一 Worker 接收。
        foreach (var worker in _children.Where(child => Service(child.Name)["role"]!.GetValue<string>() == "game"))
        {
            foreach (var peer in _children.Where(child => Service(child.Name)["role"]!.GetValue<string>() is "auth" or "gateway"))
            {
                try
                {
                    await Task.WhenAll(worker.LinkTo(_boots[peer.Name]).Task, peer.LinkTo(_boots[worker.Name]).Task)
                        .WaitAsync(TimeSpan.FromSeconds(15), _deadline);
                }
                catch (TimeoutException error)
                { throw new TimeoutException($"启动时 {worker.Name} 与 {peer.Name} 未完成双向链路登记。", error); }
            }
        }
    }

    internal int Port(string name)
    {
        var service = Service(name);
        return (service["clientPort"] ?? service["internalPort"])!.GetValue<int>();
    }

    internal Task CrashGatewayOneAsync() => CrashRoleAsync("gateway-1");

    internal async Task CrashRoleAsync(string name)
    {
        var old = _children.Single(child => child.Name == name);
        old.Process.Kill(entireProcessTree: true);
        await old.Process.WaitForExitAsync(_deadline);
        await old.Drain;
        old.Process.Dispose();
        _children.Remove(old);
    }

    internal Task RestartGatewayOneAsync(bool waitForReady = true) => RestartRoleAsync("gateway-1", waitForReady);

    internal async Task RestartRoleAsync(string name, bool waitForReady = true)
    {
        Guid oldBoot = _boots[name];
        await StartRoleAsync(name, waitForReady);
        Assert.NotEqual(oldBoot, _boots[name]);
    }

    internal async Task RestartAfterControlCrashAsync(string name)
    {
        Assert.Contains(name, new[] { "auth-1", "lobby-1" });
        await CrashRoleAsync(name);
        // 先确认旧组的每个进程实际退出，再按原证书、端口启动新 epoch。
        await StopChildrenAsync(lobbyCrashed: name == "lobby-1");
        foreach (string role in StartOrder)
        { await RestartRoleAsync(role); }
    }

    private async Task StartRoleAsync(string name, bool waitForReady = true)
    {
        if (_ports.Remove(name, out var reserved))
        { reserved.Dispose(); }
        string role = Service(name)["role"]!.GetValue<string>();
        string deployment = name == "worker-1" && LobbyLink != null ? Path.Combine(_directory.FullName, "worker-one.json") : Deployment(name == "gateway-1");
        Process process;
        if (role == "game")
        {
            string scenario = Path.Combine(Root, "examples", "data", "grid.scenario.json");
            process = Process.Start(GameWorkerProcessTests.WorkerCommand(Root, "--role", role, "--service", name,
                "--certificate", Certificate(name), "--deployment", deployment, "--scenario", scenario,
                "--seed", "42", "--control-stdin"))!;
        }
        else
        {
            process = HostProcessTests.Start(deployment, name, role, "--certificate", Certificate(name), "--control-stdin");
        }
        var child = new Child(name, process);
        _children.Add(child);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(_deadline);
        startup.CancelAfter(TimeSpan.FromSeconds(15));
        string? lastEvent = null;
        try
        {
            while (await process.StandardOutput.ReadLineAsync(startup.Token) is string line)
            {
                using var report = JsonDocument.Parse(line);
                child.ObserveLink(report.RootElement);
                lastEvent = report.RootElement.GetProperty("Event").GetString();
                if (!(waitForReady ? report.RootElement.GetProperty("Ready").GetBoolean() : lastEvent == "live"))
                { continue; }
                _boots[name] = report.RootElement.GetProperty("BootId").GetGuid();
                child.Drain = ObserveStatusAsync(child);
                return;
            }
        }
        catch (OperationCanceledException) when (!_deadline.IsCancellationRequested)
        { throw new TimeoutException($"{name} 未按期就绪，最后事件为 {lastEvent}。"); }
        throw new InvalidOperationException($"{name} 在报告 Ready 前结束了状态输出。");
    }

    private static async Task ObserveStatusAsync(Child child)
    {
        while (await child.Process.StandardOutput.ReadLineAsync() is string line)
        {
            using var status = JsonDocument.Parse(line);
            child.ObserveLink(status.RootElement);
            if (status.RootElement.TryGetProperty("Event", out var metric) && metric.GetString() is "metrics-started" or "metrics-stopped")
            { await child.Metrics.Writer.WriteAsync(status.RootElement.Clone()); }
            if (status.RootElement.TryGetProperty("Event", out var name) && name.GetString() == "unavailable")
            { child.Unavailable.TrySetResult(); }
        }
    }

    internal Task DrainRoleAsync(string name) =>
        _children.Single(child => child.Name == name).Process.StandardInput.WriteLineAsync("drain");

    internal Task WaitUnavailableAsync(string name) =>
        _children.Single(child => child.Name == name).Unavailable.Task.WaitAsync(TimeSpan.FromSeconds(10), _deadline);

    internal async Task WaitWorkerControlExpiryAsync()
    {
        var child = _children.Single(c => c.Name == "worker-1");
        await child.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(26), _deadline);
        Assert.Equal(1, child.Process.ExitCode);
        await child.Drain;
        child.Process.Dispose();
        _children.Remove(child);
    }

    internal async Task WaitCleanExitAsync(string name)
    {
        var child = _children.Single(c => c.Name == name);
        await child.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12), _deadline);
        Assert.Equal(0, child.Process.ExitCode);
    }

    private JsonObject Service(string name) => Services.Single(s => s!["serviceId"]!.GetValue<string>() == name)!.AsObject();
    private string Deployment(bool proxied) => Path.Combine(_directory.FullName, proxied ? "gateway-one.json" : "deployment.json");
    private string Certificate(string name) => Path.Combine(_directory.FullName, name + ".pfx");

    private async Task StopChildrenAsync(bool lobbyCrashed = false)
    {
        var errors = new List<string>();
        foreach (var child in _children.AsEnumerable().Reverse().ToArray())
        {
            Process process = child.Process;
            try
            {
                if (!process.HasExited)
                {
                    try
                    {
                        await process.StandardInput.WriteLineAsync("stop");
                        process.StandardInput.Close();
                    }
                    catch (IOException) when (lobbyCrashed) { /* 依赖进程可能已因失去 Lobby 自行停止。 */ }
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12));
                }
                if (process.ExitCode != 0 && !(lobbyCrashed && process.ExitCode == 1))
                { errors.Add($"{child.Name} exit {process.ExitCode}"); }
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException)
            { errors.Add($"{child.Name} {error.GetType().Name}"); }
            finally
            {
                if (!process.HasExited)
                { process.Kill(true); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12)); }
                await child.Drain;
                process.Dispose();
                _children.Remove(child);
            }
        }
        Assert.Empty(errors);
    }

    public async ValueTask DisposeAsync()
    {
        try
        { await StopChildrenAsync(); }
        finally
        {
            if (LobbyLink != null)
            { await LobbyLink.DisposeAsync(); }
            if (_workerLink != null)
            { await _workerLink.DisposeAsync(); }
            if (_clientLink != null)
            { await _clientLink.DisposeAsync(); }
            foreach (var port in _ports.Values)
            { port.Dispose(); }
            _directory.Delete(recursive: true);
        }
    }
}
