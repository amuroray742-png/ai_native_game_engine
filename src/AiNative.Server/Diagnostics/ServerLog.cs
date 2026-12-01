using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using AiNative.Server.Protocol.Messages;
using NLog;
using NLog.Common;
using NLog.Config;
using NLog.Layouts;
using NLog.Targets;
using NLog.Targets.Wrappers;

namespace AiNative.Server.Diagnostics;

/// <summary>进程拥有日志队列和归档。只接受诊断字段，禁止传入协议正文或凭证。</summary>
public sealed class ServerLog : IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly LogFactory _factory = new();
    private readonly AsyncTargetWrapper _output;
    private readonly string _serviceId;
    private readonly LogLevel _minimum;
    private readonly TextWriter _errors;
    private long _dropped;
    private long _failed;

    internal Guid BootId { get; } = Guid.NewGuid();

    public static ServerLog Open(string serviceId, IReadOnlyDictionary<string, string> options)
    {
        string directory = options.GetValueOrDefault("--log-dir") ??
            Path.Combine(Path.GetDirectoryName(Path.GetFullPath(options["--deployment"]))!, "logs");
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var level = LogLevel.FromString(options.GetValueOrDefault("--log-level") ?? "Info");
        return new ServerLog(serviceId, level, FileOutput(Path.Combine(Path.GetFullPath(directory), ServiceDirectory(serviceId), "events.jsonl")),
            4096, Console.Error);
    }

    // Prefixes isolate Windows device names. Preserve ordinal service identity on case-insensitive disks.
    internal static string ServiceDirectory(string id) => id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')
        ? "service-" + id : "id-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)));

    internal static FileTarget FileOutput(string path) => new()
    {
        FileName = Layout.FromLiteral(path),
        Layout = "${message:raw=true}",
        ArchiveEvery = FileArchivePeriod.Day,
        ArchiveAboveSize = 64L * 1024 * 1024,
        ArchiveSuffixFormat = "_{0:000}",
        MaxArchiveDays = 14,
        MaxArchiveFiles = 32
    };

    internal ServerLog(string serviceId, LogLevel minimum, Target target, int capacity, TextWriter errors)
    {
        _serviceId = serviceId;
        _minimum = minimum;
        _errors = errors;
        _output = new AsyncTargetWrapper(target, capacity, AsyncTargetWrapperOverflowAction.Discard) { Name = "server-file" };
        _output.LogEventDropped += (_, _) => Interlocked.Increment(ref _dropped);
        var config = new LoggingConfiguration(_factory);
        config.AddRuleForAllLevels(_output);
        _factory.Configuration = config;
    }

    public void Write(string name, LogLevel level, string? reason = null, ConnectionRoute? connection = null,
        Guid? playerId = null, RoomRoute? room = null, ServerPeer? peer = null, long? tick = null)
    {
        if (level < _minimum)
        { return; }
        string json = JsonSerializer.Serialize(new
        {
            utc = DateTime.UtcNow,
            level = level.Name,
            serviceId = _serviceId,
            bootId = BootId,
            @event = name,
            reason,
            connectionId = connection?.ConnectionId,
            connectionGeneration = connection?.ConnectionGeneration,
            gatewayId = connection?.GatewayId,
            gatewayBootId = connection?.GatewayBootId,
            playerId,
            roomId = room?.RoomId,
            roomIncarnation = room?.RoomIncarnation,
            controlEpoch = room?.ControlEpoch,
            peerId = peer?.ServiceId,
            peerBootId = peer?.BootId,
            tick
        }, Json);
        _output.WriteAsyncLogEvent(new AsyncLogEventInfo(new LogEventInfo(level, _serviceId, json), OnWritten));
    }

    private void OnWritten(Exception? error)
    {
        if (error != null && Interlocked.Increment(ref _failed) == 1)
        { Report("LogWriteFailed"); }
    }

    private void Report(string code)
    {
        try
        {
            _errors.WriteLine(JsonSerializer.Serialize(new
            {
                error = code,
                serviceId = _serviceId,
                bootId = BootId,
                dropped = Interlocked.Read(ref _dropped),
                writeFailures = Interlocked.Read(ref _failed)
            }));
        }
        catch (IOException) { /* stderr may also be unavailable during shutdown. */ }
    }

    public void Dispose()
    {
        _factory.Flush(TimeSpan.FromSeconds(5));
        _factory.Dispose();
        if (Interlocked.Read(ref _dropped) != 0 || Interlocked.Read(ref _failed) != 0)
        { Report("LogLossSummary"); }
    }
}
