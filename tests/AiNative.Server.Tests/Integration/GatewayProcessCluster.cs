using System;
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
internal sealed class GatewayProcessCluster : IAsyncDisposable
{
    private sealed record Child(string Name, Process Process)
    {
        internal Task Drain { get; set; } = Task.CompletedTask;
        internal TaskCompletionSource Unavailable { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private readonly JsonObject _config = DeploymentConfigurationTests.Sample();
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ainative-gateways-");
    private readonly List<Child> _children = new();
    private readonly Dictionary<string, TcpListener> _ports = new();
    private readonly CancellationToken _deadline;
    private GatewayTestRelay? _workerLink;
    private GatewayTestRelay? _clientLink;
    private Guid _gatewayBoot;

    internal string Root { get; } = HostProcessTests.Root();
    internal GatewayTestRelay WorkerLink => _workerLink!;
    internal GatewayTestRelay ClientLink => _clientLink!;
    private JsonArray Services => _config["services"]!.AsArray();

    internal GatewayProcessCluster(CancellationToken deadline) => _deadline = deadline;

    internal async Task StartAsync()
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
            var port = new TcpListener(IPAddress.Loopback, 0);
            _ports.Add(name, port);
            port.Start();
            string field = service["role"]!.GetValue<string>() == "gateway" ? "clientPort" : "internalPort";
            service[field] = ((IPEndPoint)port.LocalEndpoint).Port;
            if (service["role"]!.GetValue<string>() == "game")
            { service["gameId"] = "grid-game"; service["configurationDigest"] = digest; }
        }
        await File.WriteAllTextAsync(Deployment(false), _config.ToJsonString(), _deadline);
        var gatewayConfig = _config.DeepClone();
        _workerLink = new GatewayTestRelay(Port("worker-1"));
        _clientLink = new GatewayTestRelay(Port("gateway-1"));
        gatewayConfig["services"]!.AsArray().Single(s => s!["serviceId"]!.GetValue<string>() == "worker-1")!["internalPort"] = _workerLink.Port;
        await File.WriteAllTextAsync(Deployment(true), gatewayConfig.ToJsonString(), _deadline);
        foreach (string name in new[] { "lobby-1", "auth-1", "worker-1", "worker-2", "gateway-1", "gateway-2" })
        { await StartRoleAsync(name); }
    }

    internal int Port(string name)
    {
        var service = Service(name);
        return (service["clientPort"] ?? service["internalPort"])!.GetValue<int>();
    }

    internal async Task CrashGatewayOneAsync()
    {
        var old = _children.Single(child => child.Name == "gateway-1");
        old.Process.Kill(entireProcessTree: true);
        await old.Process.WaitForExitAsync(_deadline);
        await old.Drain;
        old.Process.Dispose();
        _children.Remove(old);
    }

    internal async Task RestartGatewayOneAsync(bool waitForReady = true)
    {
        Guid oldBoot = _gatewayBoot;
        await StartRoleAsync("gateway-1", waitForReady);
        Assert.NotEqual(oldBoot, _gatewayBoot);
    }

    private async Task StartRoleAsync(string name, bool waitForReady = true)
    {
        if (_ports.Remove(name, out var reserved))
        { reserved.Stop(); }
        string role = Service(name)["role"]!.GetValue<string>();
        string deployment = Deployment(name == "gateway-1");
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
                lastEvent = report.RootElement.GetProperty("Event").GetString();
                if (!(waitForReady ? report.RootElement.GetProperty("Ready").GetBoolean() : lastEvent == "live"))
                { continue; }
                if (name == "gateway-1")
                { _gatewayBoot = report.RootElement.GetProperty("BootId").GetGuid(); }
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
            if (status.RootElement.TryGetProperty("Event", out var name) && name.GetString() == "unavailable")
            { child.Unavailable.TrySetResult(); }
        }
    }

    internal Task DrainRoleAsync(string name) =>
        _children.Single(child => child.Name == name).Process.StandardInput.WriteLineAsync("drain");

    internal Task WaitUnavailableAsync(string name) =>
        _children.Single(child => child.Name == name).Unavailable.Task.WaitAsync(TimeSpan.FromSeconds(10), _deadline);

    internal async Task WaitCleanExitAsync(string name)
    {
        var child = _children.Single(c => c.Name == name);
        await child.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12), _deadline);
        Assert.Equal(0, child.Process.ExitCode);
    }

    private JsonObject Service(string name) => Services.Single(s => s!["serviceId"]!.GetValue<string>() == name)!.AsObject();
    private string Deployment(bool proxied) => Path.Combine(_directory.FullName, proxied ? "gateway-one.json" : "deployment.json");
    private string Certificate(string name) => Path.Combine(_directory.FullName, name + ".pfx");

    public async ValueTask DisposeAsync()
    {
        var errors = new List<string>();
        try
        {
            foreach (var child in _children.AsEnumerable().Reverse())
            {
                Process process = child.Process;
                try
                {
                    if (!process.HasExited)
                    {
                        await process.StandardInput.WriteLineAsync("stop");
                        process.StandardInput.Close();
                        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12));
                    }
                    if (process.ExitCode != 0)
                    { errors.Add($"{child.Name} exit {process.ExitCode}"); }
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException)
                { errors.Add($"{child.Name} {error.GetType().Name}"); }
                finally
                {
                    if (!process.HasExited)
                    { process.Kill(true); await process.WaitForExitAsync(); }
                    await child.Drain;
                    process.Dispose();
                }
            }
        }
        finally
        {
            if (_workerLink != null)
            { await _workerLink.DisposeAsync(); }
            if (_clientLink != null)
            { await _clientLink.DisposeAsync(); }
            foreach (var port in _ports.Values)
            { port.Stop(); }
            _directory.Delete(recursive: true);
        }
        Assert.Empty(errors);
    }
}
