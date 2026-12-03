using AiNative.Server.Rooms;
using System;
using System.Collections.Generic;
using System.Text.Json;
using AiNative.GridGame.Hosting;
using AiNative.Hosting;
using AiNative.Server.Diagnostics;
using AiNative.Server.Protocol.Messages;

namespace AiNative.GridGame.Server;

/// <summary>受控验收时由 Worker 提供构建身份和进程内证据写入器。普通对局省略此选项。</summary>
public sealed record GridRoomTraceOptions(HostEnvironment Environment, RoomEvidenceWriter Writer);

/// <summary>只在房间线程访问。记录已执行的操作，在线程释放模拟前封存可信前缀。</summary>
internal sealed class GridRoomTrace(RoomRoute route, GridRoomTraceOptions options)
{
    private const int CommandLimit = 1000;
    private const int RejectionLimit = 1000;
    private sealed record NetworkCommand(Guid OperationId, Guid PlayerId, ConnectionRoute Connection, string RequestId,
        long RequestSequence, long ExpectedTick, long? Tick, long Revision, long? InputSequence, string? Code, bool Consumed);

    private readonly List<NetworkCommand> _rejections = new();
    private readonly List<NetworkCommand> _submissions = new();
    private HostTraceRecorder? _recorder;
    private JsonElement? _replay;
    private string? _failure;

    public void Start(JsonElement configuration, GridHost host) =>
        _recorder = new HostTraceRecorder(new GridGameModule(), configuration, host, options.Environment);

    public bool CanSubmit()
    {
        if (_submissions.Count < CommandLimit)
        { return true; }
        _failure ??= "TraceCommandLimit";
        return false;
    }

    public void Submitted(GridRoomRequest request, GridCommand command, long sequence, long revision)
    {
        _submissions.Add(new NetworkCommand(request.OperationId, request.PlayerId, request.Connection, request.RequestId,
            request.RequestSequence, request.ExpectedTick, request.ExpectedTick, revision, sequence, null, true));
        _recorder!.Submitted(GridGameModule.EncodePlayCommand(command), sequence);
    }

    public void Advanced(JsonElement encoded) => _recorder!.Advanced(encoded);

    public bool RecordRejection(GridRoomRequest request, RoomCommandReply reply, long? tick, long revision)
    {
        if (_rejections.Count == RejectionLimit)
        {
            _failure ??= "TraceRejectionLimit";
            return false;
        }
        _rejections.Add(new NetworkCommand(request.OperationId, request.PlayerId, request.Connection, request.RequestId,
            request.RequestSequence, request.ExpectedTick, tick, revision, null, reply.Code, reply.Consumed));
        return true;
    }

    public void Finish(bool faulted)
    {
        if (_recorder == null)
        { return; }
        if (faulted)
        {
            _replay = _recorder.CaptureReplayPrefix();
            return;
        }
        try
        { _replay = _recorder.Finish().Replay; }
        catch
        {
            _failure ??= "TraceFinishFailed";
            _replay = _recorder.CaptureReplayPrefix();
        }
    }

    public void Publish(string? roomFailure)
    {
        string? reason = _failure ?? roomFailure ?? (_recorder == null ? "SimulationNotStarted" : null);
        if (reason != null)
        { options.Writer.MarkIncomplete(route.RoomId, reason); }
        JsonElement networkTrace = JsonSerializer.SerializeToElement(new
        {
            route,
            failure = reason,
            roomFailure,
            simulatedCommands = _submissions.Count,
            submissions = _submissions,
            trustedOperations = _recorder?.Count ?? 0,
            lastTrustedCheckpoint = reason == null ? null : _recorder?.LastCheckpoint,
            rejections = _rejections
        }, JsonSerializerOptions.Web);
        options.Writer.TryPublish(route.RoomId, _replay, networkTrace);
    }
}
