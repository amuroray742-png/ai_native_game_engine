using System;
using System.Collections.Generic;
using AiNative.Core;
using AiNative.Physics;
using AiNative.PhysicsSandbox.Hosting;

namespace AiNative.PhysicsSandbox.Server;

internal sealed class SandboxPushHistory(PhysicsSandboxModule module, int rewindSteps)
{
    private const int CheckpointInterval = 6;
    private sealed record Push(long Tick, ApplyImpulse Command, SandboxObserverHistory.Push Stamp);
    public SandboxObserverHistory Observer { get; } = new(rewindSteps, CheckpointInterval);
    private readonly List<SimulationSnapshot<SandboxState>> _checkpoints = [];
    private readonly List<Push> _pushes = [];

    public void Clear(bool sameWorld = true)
    {
        _checkpoints.Clear();
        _pushes.Clear();
        Observer.Reset(sameWorld);
    }

    public string? Advance(ref SandboxHost host, SandboxCommand? command, long? requestedTick, int seat)
    {
        long next = checked(host.Tick + 1);
        if (Observer.NeedsSeed)
        { Observer.Seed(host.Tick, host.CaptureObservation().State); }
        if (rewindSteps > 0 && (_checkpoints.Count == 0 || host.Tick % CheckpointInterval == 0))
        {
            _checkpoints.Add(host.CaptureCheckpoint());
            while (_checkpoints.Count > 1 && _checkpoints[1].Runtime.Tick <= host.Tick - rewindSteps)
            { _checkpoints.RemoveAt(0); }
            _pushes.RemoveAll(push => push.Tick <= _checkpoints[0].Runtime.Tick);
        }

        Push? incoming = null;
        if (command is ApplyImpulse impulse)
        {
            long oldest = rewindSteps == 0 ? next : Math.Max(_checkpoints[0].Runtime.Tick + 1, next - rewindSteps);
            long target = Math.Clamp(requestedTick ?? next, oldest, next);
            incoming = new Push(target, impulse, new SandboxObserverHistory.Push(seat, impulse.Id, target, next));
            if (target < next)
            { return Replay(ref host, incoming, next); }
            if (rewindSteps > 0)
            { _pushes.Add(incoming); }
        }
        if (command != null)
        { host.Submit(command); }
        var step = host.AdvanceTick();
        Observer.Record(step, incoming != null && step.Inputs[0].Result.Succeeded ? [incoming.Stamp] : []);
        // Body creation and removal commit a new rollback boundary, including stable body IDs.
        if (command is SpawnBody or RemoveBody)
        { _checkpoints.Clear(); _pushes.Clear(); }
        return command == null ? null : step.Inputs[0].Result.Error;
    }

    private string? Replay(ref SandboxHost host, Push incoming, long head)
    {
        int checkpoint = _checkpoints.FindLastIndex(frame => frame.Runtime.Tick < incoming.Tick);
        var baseline = _checkpoints[checkpoint];
        // Requests in the same physics step retain the order in which the room received them.
        var replay = new List<Push>(_pushes);
        int insert = replay.FindIndex(push => push.Tick > incoming.Tick);
        replay.Insert(insert < 0 ? replay.Count : insert, incoming);
        int cursor = replay.FindIndex(push => push.Tick > baseline.Runtime.Tick);
        var revised = new List<SimulationSnapshot<SandboxState>>();
        var revisedFrames = new List<(TickResult<IReadOnlyList<ObservedBody>> Step, List<SandboxObserverHistory.Push> Pushes)>();
        SandboxHost candidate = module.RestorePlay(baseline);
        string? error = null;
        try
        {
            while (candidate.Tick < head)
            {
                if (candidate.Tick > baseline.Runtime.Tick && candidate.Tick % CheckpointInterval == 0)
                { revised.Add(candidate.CaptureCheckpoint()); }
                long next = candidate.Tick + 1;
                int first = cursor;
                int incomingIndex = -1;
                while (cursor < replay.Count && replay[cursor].Tick == next)
                {
                    if (ReferenceEquals(replay[cursor], incoming))
                    { incomingIndex = cursor - first; }
                    candidate.Submit(replay[cursor++].Command);
                }
                var step = candidate.AdvanceTick();
                var stamps = new List<SandboxObserverHistory.Push>();
                for (int i = first; i < cursor; ++i)
                {
                    if (step.Inputs[i - first].Result.Succeeded)
                    { stamps.Add(replay[i].Stamp); }
                }
                revisedFrames.Add((step, stamps));
                if (incomingIndex >= 0)
                { error = step.Inputs[incomingIndex].Result.Error; }
            }
        }
        catch
        {
            candidate.Dispose();
            throw;
        }
        host.Dispose();
        host = candidate;
        _checkpoints.RemoveRange(checkpoint + 1, _checkpoints.Count - checkpoint - 1);
        _checkpoints.AddRange(revised);
        _pushes.Clear();
        _pushes.AddRange(replay);
        Observer.Rewind(baseline.Runtime.Tick);
        foreach (var frame in revisedFrames)
        { Observer.Record(frame.Step, frame.Pushes); }
        return error;
    }
}
