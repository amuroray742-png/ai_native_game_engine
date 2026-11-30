using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace AiNative.Server.Diagnostics;

/// <summary>本地 stdin 的单次测量窗口。每阶段固定桶数；Stop 返回汇总后释放监听资源。</summary>
public sealed class RoleMeasurementWindow : IDisposable
{
    private sealed class Distribution
    {
        internal static readonly double[] UpperMs = [0.01, 0.05, 0.1, 0.5, 1, 5, 10, 50, 100, 500, 1000];
        private readonly long[] _counts = new long[UpperMs.Length + 1];
        internal void Add(double milliseconds)
        {
            int bucket = Array.BinarySearch(UpperMs, milliseconds);
            Interlocked.Increment(ref _counts[bucket >= 0 ? bucket : ~bucket]);
        }
        internal long[] Snapshot() => (long[])_counts.Clone();
    }

    private readonly Dictionary<string, Distribution> _timings = new(StringComparer.Ordinal);
    private MeterListener? _listener;
    private long _start, _initialWorkingSet;
    private int _initialThreads;
    private sealed class ByteCount { internal long Value; }
    private ByteCount _bytes = new();
    private int[]? _collections;
    private TimeSpan _cpu;
    private long _allocated;

    public bool Handle(string command, Action<string> write)
    {
        if (command == "metrics-start" && _listener == null)
        {
            // 在启动监听前初始化固定的全部 instrument，使窗口内标签集恒定。
            foreach (var histogram in new[] { ServerMetrics.Encode, ServerMetrics.ActorWait, ServerMetrics.FrameWrite,
                         ServerMetrics.ClientReplyWrite, ServerMetrics.Simulation })
            { _timings[histogram.Name] = new Distribution(); }
            _bytes = new();
            _listener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter == ServerMetrics.Meter)
                    { listener.EnableMeasurementEvents(instrument, instrument == ServerMetrics.FrameBytes ? _bytes : _timings[instrument.Name]); }
                }
            };
            _listener.SetMeasurementEventCallback<double>((_, value, _, state) => ((Distribution)state!).Add(value));
            _listener.SetMeasurementEventCallback<long>((_, value, _, state) => Interlocked.Add(ref ((ByteCount)state!).Value, value));
            using var process = Process.GetCurrentProcess();
            _cpu = process.TotalProcessorTime;
            _initialWorkingSet = process.WorkingSet64;
            _initialThreads = process.Threads.Count;
            _collections = Enumerable.Range(0, GC.MaxGeneration + 1).Select(GC.CollectionCount).ToArray();
            _allocated = GC.GetTotalAllocatedBytes();
            _start = Stopwatch.GetTimestamp();
            _listener.Start();
            write(JsonSerializer.Serialize(new { Event = "metrics-started" }));
            return true;
        }
        if (command == "metrics-stop" && _listener != null)
        {
            Dispose();
            using var process = Process.GetCurrentProcess();
            var elapsedMs = Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
            write(JsonSerializer.Serialize(new
            {
                Event = "metrics-stopped",
                elapsedMs,
                cpuMs = (process.TotalProcessorTime - _cpu).TotalMilliseconds,
                initialWorkingSetBytes = _initialWorkingSet,
                workingSetBytes = process.WorkingSet64,
                initialThreads = _initialThreads,
                threads = process.Threads.Count,
                allocatedBytes = GC.GetTotalAllocatedBytes() - _allocated,
                collections = _collections!.Select((start, gen) => GC.CollectionCount(gen) - start).ToArray(),
                framedBytesSent = Interlocked.Read(ref _bytes.Value),
                bucketUpperMs = Distribution.UpperMs,
                stages = _timings.ToDictionary(p => p.Key, p => p.Value.Snapshot())
            }));
            return true;
        }
        return false;
    }

    public void Dispose()
    {
        _listener?.Dispose();
        _listener = null;
    }
}
