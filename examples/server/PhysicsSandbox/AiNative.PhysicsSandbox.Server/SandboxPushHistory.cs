using System.Collections.Generic;
using AiNative.Core;
using AiNative.Physics;
using AiNative.PhysicsSandbox.Hosting;
using AiNative.Server.Rooms;

namespace AiNative.PhysicsSandbox.Server;

internal sealed class SandboxPushHistory(PhysicsSandboxModule module, int rewindSteps)
{
    private const int CheckpointInterval = 6;
    private sealed record Input(SandboxCommand Action, int Seat);
    private sealed record Frame(TickResult<IReadOnlyList<ObservedBody>> Step, List<SandboxObserverHistory.Push> Pushes);
    public SandboxObserverHistory Observer { get; private set; } = new(rewindSteps, CheckpointInterval);
    private readonly FixedStepRollback<SandboxHost, SimulationSnapshot<SandboxState>, Input, Frame> _history =
        new(rewindSteps, CheckpointInterval, host => host.CaptureCheckpoint(), module.RestorePlay, Step);

    public void Clear(bool sameWorld = true)
    {
        _history.Clear();
        Observer.Reset(sameWorld);
    }

    public string? Advance(ref SandboxHost host, SandboxCommand? command, long? requestedTick, int seat)
    {
        if (Observer.NeedsSeed)
        { Observer.Seed(host.Tick, host.CaptureObservation().State); }
        long head = checked(host.Tick + 1);
        var result = _history.Advance(ref host, host.Tick, command == null ? null : new Input(command, seat), requestedTick, ApplyRevision);
        if (result.FirstTick == head)
        {
            var frame = result.Frames[0];
            Observer.Record(frame.Step, frame.Pushes);
        }
        // Creating or removing a body establishes a boundary, including its stable ID.
        if (command is SpawnBody or RemoveBody)
        { _history.Clear(); }
        if (command == null)
        { return null; }
        var applied = result.Frames[checked((int)(result.InputTick - result.FirstTick))];
        return applied.Step.Inputs[^1].Result.Error;
    }

    private void ApplyRevision(RollbackAdvance<Frame> revision)
    {
        var observer = Observer.CopyThrough(revision.FirstTick - 1);
        foreach (var frame in revision.Frames)
        { observer.Record(frame.Step, frame.Pushes); }
        Observer = observer;
    }

    private static Frame Step(SandboxHost host, IReadOnlyList<RollbackInput<Input>> inputs)
    {
        foreach (var input in inputs)
        { host.Submit(input.Command.Action); }
        var step = host.AdvanceTick();
        var pushes = new List<SandboxObserverHistory.Push>();
        for (int i = 0; i < inputs.Count; ++i)
        {
            var input = inputs[i];
            if (input.Command.Action is ApplyImpulse impulse && step.Inputs[i].Result.Succeeded)
            { pushes.Add(new(input.Command.Seat, impulse.Id, input.AppliedTick, input.ReceivedTick)); }
        }
        return new Frame(step, pushes);
    }
}
