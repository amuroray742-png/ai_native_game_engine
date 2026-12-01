using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Server.Diagnostics;
using NLog;
using NLog.Targets;
using NLog.Time;
using Xunit;

namespace AiNative.Server.Tests.Diagnostics;

[CollectionDefinition(nameof(ServerLogClockCollection), DisableParallelization = true)]
public sealed class ServerLogClockCollection { }

[Collection(nameof(ServerLogClockCollection))]
public sealed class ServerLogTests
{
    private sealed class FutureClock : TimeSource
    {
        public override DateTime Time => DateTime.UtcNow.AddDays(20);
        public override DateTime FromSystemTime(DateTime systemTime) => systemTime.ToUniversalTime();
    }

    [Fact]
    public void DisposeFlushesAcceptedLevelsAcrossRotationsAndRestarts()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "events.jsonl");
            using var errors = new StringWriter();
            for (int boot = 0; boot < 3; boot++)
            {
                var target = ServerLog.FileOutput(path);
                target.ArchiveAboveSize = 200;
                using var log = new ServerLog("gateway-1", LogLevel.Warn, target, 64, errors);
                log.Write("filtered", LogLevel.Info);
                for (int index = 0; index < 8; index++)
                { log.Write("disconnect", LogLevel.Warn, "read-idle-timeout", tick: boot * 8 + index); }
            }
            Assert.Empty(errors.ToString());
            string[] files = Directory.GetFiles(directory.FullName, "*.jsonl");
            Assert.True(files.Length > 1, string.Join(", ", files));
            string[] lines = files.SelectMany(File.ReadAllLines).ToArray();
            var records = lines.Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
            Assert.Equal(Enumerable.Range(0, 24), records.Select(r => r.GetProperty("tick").GetInt32()).Order());
            Assert.Equal(3, records.Select(r => r.GetProperty("bootId").GetGuid()).Distinct().Count());
            Assert.All(records, r =>
            {
                Assert.Equal("Warn", r.GetProperty("level").GetString());
                Assert.Equal("disconnect", r.GetProperty("event").GetString());
                Assert.Equal("gateway-1", r.GetProperty("serviceId").GetString());
                Assert.Equal(DateTimeKind.Utc, r.GetProperty("utc").GetDateTime().Kind);
            });
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void RestartRemovesArchivesPastRetention()
    {
        var directory = Directory.CreateTempSubdirectory();
        var clock = TimeSource.Current;
        try
        {
            var path = Path.Combine(directory.FullName, "events.jsonl");
            string expired = Path.Combine(directory.FullName, "events_009.jsonl");
            File.WriteAllText(expired, "expired");
            TimeSource.Current = new FutureClock();
            using var errors = new StringWriter();
            using (var log = new ServerLog("worker-1", LogLevel.Info, ServerLog.FileOutput(path), 32, errors))
            { log.Write("ready", LogLevel.Info); }
            Assert.Empty(errors.ToString());
            Assert.DoesNotContain("expired", Directory.GetFiles(directory.FullName).SelectMany(File.ReadAllLines));
        }
        finally
        {
            TimeSource.Current = clock;
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task SlowDiskDropsOverflowWithoutBlockingTheProducer()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var target = new MethodCallTarget("slow", (_, _) =>
        {
            started.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10)))
            { throw new TimeoutException(); }
        });
        using var errors = new StringWriter();
        using (var log = new ServerLog("worker-1", LogLevel.Info, target, 1, errors))
        {
            log.Write("first", LogLevel.Info);
            try
            {
                Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
                await Task.Run(() =>
                {
                    for (int index = 0; index < 20; index++)
                    { log.Write("queued", LogLevel.Info); }
                }).WaitAsync(TimeSpan.FromSeconds(2));
            }
            finally { release.Set(); }
        }
        var summary = JsonSerializer.Deserialize<JsonElement>(errors.ToString());
        Assert.Equal(19, summary.GetProperty("dropped").GetInt64());
        Assert.Equal(0, summary.GetProperty("writeFailures").GetInt64());
    }

    [Theory]
    [InlineData("gw", "GW")]
    [InlineData("con", "CON")]
    [InlineData("a", "a.")]
    public void ServiceDirectoriesAreDistinctOnCaseInsensitiveDisks(string left, string right)
    {
        Assert.False(string.Equals(ServerLog.ServiceDirectory(left), ServerLog.ServiceDirectory(right), StringComparison.OrdinalIgnoreCase));
        Assert.StartsWith("service-", ServerLog.ServiceDirectory(left));
    }

    [Fact]
    public void FileFailureIsReportedOnceAndCountedAtShutdown()
    {
        string file = Path.GetTempFileName();
        try
        {
            using var errors = new StringWriter();
            using (var log = new ServerLog("auth-1", LogLevel.Info, ServerLog.FileOutput(Path.Combine(file, "auth.jsonl")), 32, errors))
            {
                for (int index = 0; index < 3; index++)
                { log.Write("ready", LogLevel.Info); }
            }
            var diagnostics = errors.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
            Assert.Equal(new[] { "LogWriteFailed", "LogLossSummary" }, diagnostics.Select(d => d.GetProperty("error").GetString()));
            Assert.Equal(3, diagnostics[1].GetProperty("writeFailures").GetInt64());
        }
        finally { File.Delete(file); }
    }
}
