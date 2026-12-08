namespace AiNative.Server.Rooms;

/// <summary>一个席位最后消费的请求。重发只返回回执，随首个结果投递的画面和事件不能重播。</summary>
internal sealed class SeatCommandHistory
{
    private string? _digest;
    internal RoomCommandReply? Last { get; private set; }
    internal long Sequence => Last?.RequestSequence ?? 0;

    internal string? Check(RoomInput request, out RoomCommandReply? replay)
    {
        replay = null;
        if (Last != null && request.RequestSequence == Sequence)
        {
            if (_digest != request.Digest)
            { return "SequenceConflict"; }
            replay = Last with { RequestId = request.RequestId };
            return null;
        }
        if (request.RequestSequence <= Sequence)
        { return "SequenceTooOld"; }
        if (request.RequestSequence - Sequence != 1)
        { return "SequenceGap"; }
        return null;
    }

    internal void Remember(RoomInput request, RoomCommandReply result)
    {
        _digest = request.Digest;
        Last = result with { Events = null, Observation = null, ActorSeat = null, Status = null, EndReason = null };
    }
}
