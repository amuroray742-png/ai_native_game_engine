using System;
using Google.Protobuf;

namespace AiNative.Server.Rooms;

/// <summary>请求消费、规则裁决与画面投递分开。只有首次结算的手动回合携带完整画面。</summary>
public sealed record RoomCommandReply
{
    public string RequestId
    {
        get; private init;
    }
    public long RequestSequence
    {
        get;
    }
    public string Code
    {
        get;
    }
    public bool Consumed
    {
        get;
    }
    public long? InputSequence
    {
        get; private init;
    }
    public long? Tick
    {
        get; private init;
    }
    public bool? Accepted
    {
        get; private init;
    }
    public string? RuleError
    {
        get; private init;
    }
    public long Revision
    {
        get;
    }
    public ByteString? Events
    {
        get; private init;
    }
    public ByteString? Observation
    {
        get; private init;
    }
    public int? ActorSeat
    {
        get; private init;
    }
    public string? Status
    {
        get; private init;
    }
    public string? EndReason
    {
        get; private init;
    }

    private RoomCommandReply(RoomInput request, string code, bool consumed, long? tick, long revision)
    {
        RequestId = request.RequestId;
        RequestSequence = request.RequestSequence;
        Code = code;
        Consumed = consumed;
        Tick = tick;
        Revision = revision;
    }

    internal static RoomCommandReply Started(RoomInput request, long tick, long revision) =>
        new(request, "Ok", consumed: true, tick, revision)
        {
            Accepted = true
        };

    internal static RoomCommandReply Rejected(RoomInput request, string code, bool consumed, long? tick, long revision)
    {
        RequireError(code);
        return new RoomCommandReply(request, code, consumed, tick, revision);
    }

    internal static RoomCommandReply HostedRejection(RoomInput request, string code, bool consumed, long? tick, long revision) =>
        Rejected(request, code, consumed, tick, revision) with
        {
            Accepted = false
        };

    internal static RoomCommandReply Settled(RoomInput request, long inputSequence, long tick,
        bool accepted, string? ruleError, long revision)
    {
        if (accepted != (ruleError == null))
        {
            throw new ArgumentException("Rule result disagrees with its error.", nameof(ruleError));
        }
        if (ruleError != null)
        {
            RequireError(ruleError);
        }
        if (inputSequence <= 0 || tick <= 0)
        {
            throw new ArgumentException("A settled command needs a positive sequence and tick.");
        }
        return new RoomCommandReply(request, accepted ? "Ok" : "RuleRejected", consumed: true, tick, revision)
        {
            InputSequence = inputSequence,
            Accepted = accepted,
            RuleError = ruleError
        };
    }

    // 实时房间的控制动作可以没有输入序号，拒绝原因直接作为回执码。
    internal static RoomCommandReply Realtime(RoomInput request, long? inputSequence, long? tick,
        string? error, long revision)
    {
        if (error != null)
        {
            RequireError(error);
        }
        return new RoomCommandReply(request, error ?? "Ok", consumed: true, tick, revision)
        {
            InputSequence = inputSequence,
            Accepted = error == null,
            RuleError = error
        };
    }

    /// <summary>双人回合使用席位 0 或 1。事件与画面必须成对提供，终局须附 GameWon 或 GameDraw。</summary>
    public static RoomCommandReply Turn(RoomInput request, long inputSequence, long tick, string? ruleError,
        long revision, ByteString events, ByteString observation, int actorSeat, string? endReason)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentOutOfRangeException.ThrowIfNegative(actorSeat);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(actorSeat, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(revision);
        if (endReason is not (null or "GameWon" or "GameDraw"))
        {
            throw new ArgumentException("Expected a normal turn outcome.", nameof(endReason));
        }
        return Settled(request, inputSequence, tick, accepted: ruleError == null, ruleError, revision) with
        {
            Events = events,
            Observation = observation,
            ActorSeat = actorSeat,
            Status = endReason == null ? "Running" : "Finished",
            EndReason = endReason
        };
    }

    private static void RequireError(string code)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        if (code == "Ok")
        {
            throw new ArgumentException("A rejection cannot use the success code.", nameof(code));
        }
    }

    internal RoomCommandReply ReceiptOnly() => Events == null ? this : this with
    {
        Events = null,
        Observation = null,
        ActorSeat = null,
        Status = null,
        EndReason = null
    };

    internal RoomCommandReply Replay(string requestId) => ReceiptOnly() with { RequestId = requestId };

    internal RoomCommandReply ReportThrough(long tick)
    {
        if (Events != null || !Tick.HasValue || tick < Tick.Value)
        {
            throw new InvalidOperationException("Invalid progress for a queued receipt.");
        }
        return this with
        {
            Tick = tick
        };
    }
}
