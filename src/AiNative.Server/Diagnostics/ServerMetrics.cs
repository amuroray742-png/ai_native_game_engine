using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace AiNative.Server.Diagnostics;

/// <summary>固定名称的进程级仪表。无监听者时跳过计时，不记录业务标识或正文。</summary>
public static class ServerMetrics
{
    internal static readonly Meter Meter = new("AiNative.Server");
    internal static readonly Histogram<double> Encode = Histogram("server.encode");
    internal static readonly Histogram<double> ActorWait = Histogram("server.actor.wait");
    internal static readonly Histogram<double> FrameWrite = Histogram("server.frame.write");
    internal static readonly Histogram<double> ClientReplyWrite = Histogram("server.gateway.reply.write");
    public static readonly Histogram<double> Simulation = Histogram("server.room.advance");
    internal static readonly Counter<long> FrameBytes = Meter.CreateCounter<long>("server.frame.bytes.sent", "By");

    private static Histogram<double> Histogram(string name) => Meter.CreateHistogram<double>(name, "ms");

    public static long Start(Histogram<double> metric) => metric.Enabled ? Stopwatch.GetTimestamp() : 0;

    public static void Finish(Histogram<double> metric, long start)
    {
        if (start != 0)
        { metric.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds); }
    }
}
