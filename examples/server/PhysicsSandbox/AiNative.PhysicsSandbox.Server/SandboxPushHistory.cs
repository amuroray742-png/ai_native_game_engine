using System;
using System.Collections.Generic;
using AiNative.Core;
using AiNative.PhysicsSandbox.Hosting;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;

namespace AiNative.PhysicsSandbox.Server;

internal sealed class SandboxPushHistory(PhysicsSandboxModule module)
{
    private const int CheckpointInterval = 6;
    private sealed record Push(long Tick, ApplyImpulse Command);
    private readonly List<SimulationSnapshot<SandboxState>> _checkpoints = [];
    private readonly List<Push> _pushes = [];

    public void Clear()
    {
        _checkpoints.Clear();
        _pushes.Clear();
    }

    public string? Advance(ref SandboxHost host, SandboxCommand? command, long? requestedTick)
    {
        long next = checked(host.Tick + 1);
        if (_checkpoints.Count == 0 || host.Tick % CheckpointInterval == 0)
        {
            _checkpoints.Add(host.CaptureCheckpoint());
            while (_checkpoints.Count > 1 && _checkpoints[1].Runtime.Tick <= host.Tick - SandboxWire.PushHistorySteps)
            { _checkpoints.RemoveAt(0); }
            _pushes.RemoveAll(push => push.Tick <= _checkpoints[0].Runtime.Tick);
        }

        if (command is ApplyImpulse impulse)
        {
            long oldest = Math.Max(_checkpoints[0].Runtime.Tick + 1, next - SandboxWire.PushHistorySteps);
            long target = Math.Clamp(requestedTick ?? next, oldest, next);
            if (target < next)
            { return Replay(ref host, new Push(target, impulse), next); }
            _pushes.Add(new Push(next, impulse));
        }
        if (command != null)
        { host.Submit(command); }
        var step = host.AdvanceTick();
        // Body creation and removal commit a new rollback boundary, including stable body IDs.
        if (command is SpawnBody or RemoveBody)
        { Clear(); }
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
        return error;
    }
}
