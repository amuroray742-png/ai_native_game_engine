using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace AiNative.Server.Tests.Performance;

internal static class PerformanceEvidence
{
    // 采用 nearest rank；无成功样本的百分位保留 null。
    internal static object Percentiles(IEnumerable<double> milliseconds)
    {
        double[] sorted = milliseconds.Order().ToArray();
        return new { samples = sorted.Length, p50Ms = Rank(.50), p95Ms = Rank(.95), p99Ms = Rank(.99) };
        double? Rank(double fraction) => sorted.Length == 0 ? null : sorted[(int)Math.Ceiling(sorted.Length * fraction) - 1];
    }

    internal static void Write(string name, object measurements)
    {
        string? directory = Environment.GetEnvironmentVariable("AINATIVE_SERVER_EVIDENCE");
        if (string.IsNullOrWhiteSpace(directory))
        { return; }
        if (!Path.IsPathFullyQualified(directory))
        { throw new ArgumentException("证据目录必须使用绝对路径。"); }
        var report = new
        {
            utc = DateTimeOffset.UtcNow,
            runtime = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            logicalProcessors = Environment.ProcessorCount,
            availableMemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name,
            network = "loopback",
            measurements
        };
        var options = new JsonSerializerOptions { WriteIndented = true };
        byte[] output = JsonSerializer.SerializeToUtf8Bytes(report, options);
        Directory.CreateDirectory(directory);
        using var file = new FileStream(Path.Combine(directory, name + ".json"), FileMode.CreateNew);
        file.Write(output);
    }
}
