using System;
using System.Collections.Generic;

namespace AiNative.Server.Rooms;

/// <summary>一次固定步输入。AppliedTick 是实际执行步，ReceivedTick 是服务器收到它的结算步。</summary>
public readonly record struct RollbackInput<TCommand>(TCommand Command, long AppliedTick, long ReceivedTick);

/// <summary>从 FirstTick 开始的连续逐步结果，包含补算修订的历史。新输入是 InputTick 上的最后一笔。</summary>
public readonly record struct RollbackAdvance<TFrame>(long FirstTick, long InputTick, IReadOnlyList<TFrame> Frames);

/// <summary>房间线程独占的固定步回算历史，每步可接收一条新输入。窗口在构造时固定，零表示按到达步执行。
/// 历史保留命令和检查点的引用，二者必须不可变，检查点应为无需显式释放的托管数据。
/// capture 保存完整独立检查点，restore 据此创建独立世界。step 只推进给定世界，返回可保留的结果，
/// 不对外发布事件。玩法在 Advance 成功后发布修订，非回算操作执行后调用 Clear 建立边界。</summary>
public sealed class FixedStepRollback<TWorld, TCheckpoint, TCommand, TFrame>
    where TWorld : class, IDisposable where TCommand : class
{
    private readonly int _window, _interval;
    private readonly Func<TWorld, TCheckpoint> _capture;
    private readonly Func<TCheckpoint, TWorld> _restore;
    private readonly Func<TWorld, IReadOnlyList<RollbackInput<TCommand>>, TFrame> _step;
    private readonly List<(long Tick, TCheckpoint State)> _checkpoints = [];
    private readonly List<RollbackInput<TCommand>> _inputs = [];

    public FixedStepRollback(int windowSteps, int checkpointInterval, Func<TWorld, TCheckpoint> capture,
        Func<TCheckpoint, TWorld> restore, Func<TWorld, IReadOnlyList<RollbackInput<TCommand>>, TFrame> step)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(windowSteps);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(checkpointInterval);
        _window = windowSteps;
        _interval = checkpointInterval;
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));
        _restore = restore ?? throw new ArgumentNullException(nameof(restore));
        _step = step ?? throw new ArgumentNullException(nameof(step));
    }

    public void Clear()
    {
        _checkpoints.Clear();
        _inputs.Clear();
    }

    /// <summary>从 currentTick 推进一步。迟到输入按目标步和接收顺序在候选世界中重放；
    /// 成功后才替换并释放原世界。调用者拥有最终世界。可选的 applyRevision 在替换世界前接收修订的帧，
    /// 应在私有副本中重建派生历史，全部成功后才替换自己的历史。</summary>
    public RollbackAdvance<TFrame> Advance(ref TWorld world, long currentTick, TCommand? command, long? requestedTick = null,
        Action<RollbackAdvance<TFrame>>? applyRevision = null)
    {
        long next = checked(currentTick + 1);
        if (_window > 0 && (_checkpoints.Count == 0 || (currentTick % _interval == 0 && _checkpoints[^1].Tick != currentTick)))
        {
            _checkpoints.Add((currentTick, _capture(world)));
            while (_checkpoints.Count > 1 && _checkpoints[1].Tick <= currentTick - _window)
            { _checkpoints.RemoveAt(0); }
            _inputs.RemoveAll(input => input.AppliedTick <= _checkpoints[0].Tick);
        }
        if (command == null)
        { return new(next, next, [_step(world, [])]); }
        long oldest = _window == 0 ? next : Math.Max(_checkpoints[0].Tick + 1, next - _window);
        long target = Math.Clamp(requestedTick ?? next, oldest, next);
        var incoming = new RollbackInput<TCommand>(command, target, next);
        if (target < next)
        { return Replay(ref world, incoming, applyRevision); }
        var frame = _step(world, [incoming]);
        if (_window > 0)
        { _inputs.Add(incoming); }
        return new(next, next, [frame]);
    }

    private RollbackAdvance<TFrame> Replay(ref TWorld world, RollbackInput<TCommand> incoming,
        Action<RollbackAdvance<TFrame>>? applyRevision)
    {
        int index = _checkpoints.FindLastIndex(item => item.Tick < incoming.AppliedTick);
        var baseline = _checkpoints[index];
        var replay = new List<RollbackInput<TCommand>>(_inputs);
        int insert = replay.FindIndex(input => input.AppliedTick > incoming.AppliedTick);
        replay.Insert(insert < 0 ? replay.Count : insert, incoming);
        int cursor = replay.FindIndex(input => input.AppliedTick > baseline.Tick);
        var checkpoints = new List<(long, TCheckpoint)>();
        var frames = new List<TFrame>();
        var revised = new RollbackAdvance<TFrame>(baseline.Tick + 1, incoming.AppliedTick, frames);
        var candidate = _restore(baseline.State);
        try
        {
            for (long tick = baseline.Tick; tick < incoming.ReceivedTick; ++tick)
            {
                if (tick > baseline.Tick && tick % _interval == 0)
                { checkpoints.Add((tick, _capture(candidate))); }
                int first = cursor;
                while (cursor < replay.Count && replay[cursor].AppliedTick == tick + 1)
                { ++cursor; }
                frames.Add(_step(candidate, cursor == first ? [] : replay.GetRange(first, cursor - first)));
            }
            applyRevision?.Invoke(revised);
        }
        catch
        {
            candidate.Dispose();
            throw;
        }
        var previous = world;
        world = candidate;
        _checkpoints.RemoveRange(index + 1, _checkpoints.Count - index - 1);
        _checkpoints.AddRange(checkpoints);
        _inputs.Clear();
        _inputs.AddRange(replay);
        previous.Dispose();
        return revised;
    }
}
