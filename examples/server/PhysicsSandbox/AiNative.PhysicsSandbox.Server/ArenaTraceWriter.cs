using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace AiNative.PhysicsSandbox.Server;

/// <summary>一个 Worker 共享一条有界写入队列。接管输出的所有权，停服时排空并报告写入失败。</summary>
public sealed class ArenaTraceWriter : IAsyncDisposable
{
    internal readonly record struct Sample(int Seat, Vector3 Position, int ContactStarts);
    internal sealed record Frame(Guid Room, long Tick, long Replayed, IReadOnlyList<Sample> Samples);

    private readonly Channel<Frame> _queue = Channel.CreateBounded<Frame>(
        new BoundedChannelOptions(1024) { SingleReader = true, AllowSynchronousContinuations = false });
    private readonly Task _writing;

    public ArenaTraceWriter(TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(output);
        _writing = Task.Run(() => WriteAsync(output));
    }

    internal void Publish(Frame frame)
    {
        if (!_queue.Writer.TryWrite(frame))
        {
            // 报告不完整的证据。不能等待磁盘、覆盖历史或使已经结算的对局失败。
            _queue.Writer.TryComplete(new IOException("球赛诊断队列已满，轨迹不完整。"));
        }
    }

    private async Task WriteAsync(TextWriter output)
    {
        try
        {
            await using (output)
            {
                output.WriteLine("room,tick,seat,x,y,z,replayed,contactStartedWithSeats");
                await foreach (var frame in _queue.Reader.ReadAllAsync())
                {
                    foreach (var sample in frame.Samples)
                    {
                        var p = sample.Position;
                        output.WriteLine(FormattableString.Invariant(
                            $"{frame.Room},{frame.Tick},{sample.Seat},{p.X:R},{p.Y:R},{p.Z:R},{frame.Replayed},{sample.ContactStarts}"));
                    }
                }
            }
        }
        finally
        {
            _queue.Writer.TryComplete();
        }
    }

    public ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        return new ValueTask(_writing);
    }
}

/// <summary>只保留回算窗口内每步的最新采样。候选世界只生成值，提交后才能更新此缓冲。</summary>
internal sealed class ArenaRoomTrace(ArenaTraceWriter writer, Guid room)
{
    private readonly Dictionary<long, ArenaTraceWriter.Frame> _pending = new();
    private long _published;

    internal static IReadOnlyList<ArenaTraceWriter.Sample> Capture(ArenaSimulation world)
    {
        var players = world.Players;
        var samples = new List<ArenaTraceWriter.Sample>(players.Count);
        foreach (var player in players)
        {
            if (player.BodyId == 0)
            {
                continue;
            }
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
            var body = world.Bodies.First(b => b.Id == player.BodyId);
            samples.Add(new ArenaTraceWriter.Sample(player.Seat, body.Position, starts));
        }
        return samples.AsReadOnly();
    }

    internal void Record(long tick, long replayed, IReadOnlyList<ArenaTraceWriter.Sample> samples)
    {
        // 检查点可能早于可修改窗口。重演这段前缀不能再次写出已确认的步。
        if (tick <= _published)
        {
            return;
        }
        _pending[tick] = new ArenaTraceWriter.Frame(room, tick, replayed, samples);
    }

    internal void PublishThrough(long confirmedTick)
    {
        while (_published < confirmedTick && _pending.Remove(_published + 1, out var frame))
        {
            writer.Publish(frame);
            _published = frame.Tick;
        }
    }
}
