using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace AiNative.Server.Diagnostics;

/// <summary>受控验收的本地单消费者。额度包含写入中的记录；房间只交付独立 JSON，不等待磁盘。</summary>
public sealed class RoomEvidenceWriter
{
    private sealed record Publication(Guid RoomId, JsonElement? Replay, JsonElement NetworkTrace, long Bytes);

    private readonly string _directory;
    private readonly int _capacity;
    private readonly long _maxBytes;
    private readonly object _gate = new();
    private readonly Channel<Publication> _queue;
    private readonly Task _drained;
    private int _pending;
    private long _bytes;
    private long _incomplete;
    private string? _firstFailure;

    public RoomEvidenceWriter(string outputDirectory, int capacity = 8, long maxBytes = 64 * 1024 * 1024)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        _directory = Path.GetFullPath(outputDirectory);
        _capacity = capacity;
        _maxBytes = maxBytes;
        _queue = Channel.CreateBounded<Publication>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            AllowSynchronousContinuations = false
        });
        _drained = DrainAsync();
    }

    public long IncompleteCount => Interlocked.Read(ref _incomplete);
    public string? FirstFailure => Volatile.Read(ref _firstFailure);

    public void MarkIncomplete(Guid roomId, string reason)
    {
        Interlocked.CompareExchange(ref _firstFailure, $"{roomId:D} {reason}", null);
        Interlocked.Increment(ref _incomplete);
    }

    public bool TryPublish(Guid roomId, JsonElement? replay, JsonElement networkTrace)
    {
        if (!replay.HasValue)
        {
            MarkIncomplete(roomId, "ReplayUnavailable");
        }
        long bytes = JsonMarshal.GetRawUtf8Value(networkTrace).Length;
        if (replay.HasValue)
        {
            bytes += JsonMarshal.GetRawUtf8Value(replay.Value).Length;
        }
        lock (_gate)
        {
            if (_pending >= _capacity || bytes > _maxBytes - _bytes)
            {
                MarkIncomplete(roomId, "EvidenceQueueFull");
                return false;
            }
            if (!_queue.Writer.TryWrite(new Publication(roomId, replay?.Clone(), networkTrace.Clone(), bytes)))
            {
                MarkIncomplete(roomId, "EvidenceWriterStopped");
                return false;
            }
            _pending++;
            _bytes += bytes;
            return true;
        }
    }

    // 宿主先回收所有房间，再关闭投递并核对整个 Worker 的证据状态。
    public async Task CompleteAsync()
    {
        _queue.Writer.TryComplete();
        await _drained.ConfigureAwait(false);
        if (IncompleteCount != 0)
        {
            throw new IOException($"EvidenceIncomplete ({IncompleteCount}): {FirstFailure}");
        }
    }

    private async Task DrainAsync()
    {
        await foreach (Publication entry in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                Publish(entry);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                MarkIncomplete(entry.RoomId, exception.Message);
            }
            finally
            {
                lock (_gate)
                {
                    _pending--;
                    _bytes -= entry.Bytes;
                }
            }
        }
    }

    private void Publish(Publication entry)
    {
        Directory.CreateDirectory(_directory);
        string destination = Path.Combine(_directory, entry.RoomId.ToString("D"));
        string staging = Path.Combine(_directory, $".pending-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            if (entry.Replay.HasValue)
            {
                File.WriteAllBytes(Path.Combine(staging, "replay.json"), JsonMarshal.GetRawUtf8Value(entry.Replay.Value));
            }
            File.WriteAllBytes(Path.Combine(staging, "network-trace.json"), JsonMarshal.GetRawUtf8Value(entry.NetworkTrace));
            Directory.Move(staging, destination);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
        }
    }
}
