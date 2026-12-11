using System;
using System.Collections.Generic;
using AiNative.Hosting;

namespace AiNative.Server.Rooms;

/// <summary>房间线程独占的目标步输入队列。玩法提交不可变的完整按键采样，负责在模拟中延续持续输入。
/// holdMask 指定缺帧时沿用的键，其余键仅在提交步触发。持续键相同时由玩法比较摇杆等附加值。</summary>
public sealed class TargetStepInputQueue<TCommand> where TCommand : class
{
    private sealed class Seat(ulong holdMask)
    {
        internal readonly ButtonInputHistory<TCommand> History = new(holdMask);
        internal long LastTarget;
        internal long FirstAfterReset;
    }

    private sealed record Pending(Seat Seat, long Target, ulong Buttons, TCommand Command,
        long Sequence, Action<string?, long?> Complete);

    private readonly Dictionary<int, Seat> _seats = [];
    private readonly List<Pending> _pending = [];
    private readonly List<RequestedInput<TCommand>> _releases = [];
    private readonly ulong _holdMask;
    private readonly int _maximumLead;
    private readonly Func<TCommand, TCommand, bool> _sameHeldValues;
    private long _sequence;

    public TargetStepInputQueue(IReadOnlyList<int> seats, int maximumLead, ulong holdMask,
        Func<TCommand, TCommand, bool> sameHeldValues)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumLead);
        _maximumLead = maximumLead;
        _holdMask = holdMask;
        _sameHeldValues = sameHeldValues ?? throw new ArgumentNullException(nameof(sameHeldValues));
        foreach (int seat in seats)
        {
            _seats.Add(seat, new Seat(holdMask));
        }
    }

    /// <summary>有效的采样按接收顺序分配输入序号，等到目标步结算。未知席位、重复或过远的目标步立即回绝。
    /// 回调在房间线程执行，须正常返回，每个请求只结清一次。</summary>
    public void Submit(int seat, long currentTick, long targetTick, ulong buttons, TCommand command,
        Action<string?, long?> complete)
    {
        if (!_seats.TryGetValue(seat, out var state))
        {
            complete("InvalidMessage", null);
            return;
        }
        if (targetTick <= state.LastTarget || targetTick - currentTick > _maximumLead)
        {
            complete("InvalidInputTick", null);
            return;
        }
        state.LastTarget = targetTick;
        _pending.Add(new Pending(state, Math.Max(targetTick, state.FirstAfterReset), buttons, command,
            checked(++_sequence), complete));
    }

    /// <summary>推进一个固定步，将所有到期差异作为一批交给回算。超出窗口的输入在最早可用步比较。
    /// 模拟成功后更新输入历史并发回执；模拟失败时待处理请求仍可由房间取消。</summary>
    public RollbackAdvance<TFrame> Advance<TWorld, TCheckpoint, TFrame>(ref TWorld world, long currentTick,
        FixedStepRollback<TWorld, TCheckpoint, TCommand, TFrame> rollback) where TWorld : class, IDisposable
    {
        long next = checked(currentTick + 1);
        long earliest = rollback.EarliestInputTick(currentTick);
        if (!_pending.Exists(item => item.Target <= next))
        {
            var step = rollback.AdvanceBatch(ref world, currentTick, _releases);
            _releases.Clear();
            return step;
        }

        var due = _pending.FindAll(item => item.Target <= next);
        var changes = new List<RequestedInput<TCommand>>(_releases);
        var latestInBatch = new Dictionary<Seat, Pending>();
        foreach (var item in due)
        {
            long target = Math.Max(earliest, item.Target);
            // 同一席位的目标步递增，窗口截断后多个采样也可能落在同一步。
            ulong previousButtons;
            TCommand? previous;
            if (latestInBatch.TryGetValue(item.Seat, out var last))
            {
                previousButtons = last.Buttons;
                previous = last.Command;
            }
            else
            {
                previousButtons = item.Seat.History.At(target, out previous);
            }
            if (item.Buttons != (previousButtons & _holdMask) ||
                (item.Buttons != 0 && previous != null && !_sameHeldValues(previous, item.Command)))
            {
                changes.Add(new RequestedInput<TCommand>(item.Command, target));
            }
            latestInBatch[item.Seat] = item;
        }

        // 等价采样也要记入席位历史并确认，只将影响模拟的采样交给回算。
        var result = rollback.AdvanceBatch(ref world, currentTick, changes);
        _releases.Clear();
        _pending.RemoveAll(item => item.Target <= next);
        foreach (var item in due)
        {
            item.Seat.History.Record(Math.Max(earliest, item.Target), item.Buttons, item.Command);
        }
        foreach (var seat in latestInBatch.Keys)
        {
            seat.History.PruneBefore(earliest);
        }
        foreach (var item in due)
        {
            item.Complete(null, item.Sequence);
        }
        return result;
    }

    /// <summary>撤销一席未结算的采样。下一步先执行玩法提供的松键或离场命令，再处理恢复后的新输入。
    /// 松键作为真实输入保留，之后重演该步时同样生效。</summary>
    public void ResetSeat(int seat, long currentTick, TCommand release, string reason)
    {
        var state = _seats[seat];
        var cancelled = _pending.FindAll(item => item.Seat == state);
        _pending.RemoveAll(item => item.Seat == state);
        long next = checked(currentTick + 1);
        state.LastTarget = 0;
        state.FirstAfterReset = next;
        state.History.Clear();
        state.History.Record(next, 0, release);
        _releases.Add(new RequestedInput<TCommand>(release, next));
        foreach (var item in cancelled)
        {
            item.Complete(reason, null);
        }
    }

    /// <summary>房间整体失去控制或关闭时，按席位结清挂起请求并清空持续输入。</summary>
    public void ResetAll(long currentTick, Func<int, TCommand> release, string reason)
    {
        foreach (int seat in _seats.Keys)
        {
            ResetSeat(seat, currentTick, release(seat), reason);
        }
    }
}
