using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using AiNative.Core;
using AiNative.Hosting;
using AiNative.Physics;
using AiNative.PhysicsSandbox.Hosting;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
using AiNative.Server.Rooms;
using WireAction = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action;

namespace AiNative.PhysicsSandbox.Server;

internal sealed class SandboxPushHistory
{
    private const int CheckpointInterval = 6;
    internal sealed class Input(int seat, IReadOnlyList<Command> actions)
    {
        public int Seat { get; } = seat;
        public IReadOnlyList<Command> Actions { get; } = actions;
    }
    private sealed record Frame(TickResult<IReadOnlyList<ObservedBody>> Step, List<SandboxObserverHistory.Push> Pushes,
        Dictionary<Input, string?>? Results, string?[]? SeatErrors);
    public SandboxObserverHistory Observer { get; private set; }
    public long ReplayedSteps { get; private set; }
    public bool PredictsHeldButtons => _holdMask != 0;
    private readonly FixedStepRollback<SandboxHost, SimulationSnapshot<SandboxState>, Input, Frame> _history;
    private readonly ButtonInputHistory<Command>[] _buttons;
    private readonly ulong _holdMask;
    private readonly string?[]?[] _heldErrors;

    internal SandboxPushHistory(PhysicsSandboxModule module, int rewindSteps, ulong holdMask = SandboxInputFrame.HoldMask)
    {
        ulong pushes = SandboxInputFrame.Bit(WireAction.PushX) | SandboxInputFrame.Bit(WireAction.PushY) |
            SandboxInputFrame.Bit(WireAction.PushHorizontal);
        if ((holdMask & ~pushes) != 0)
        { throw new System.ArgumentOutOfRangeException(nameof(holdMask)); }
        _holdMask = holdMask;
        _heldErrors = holdMask == 0 ? [] : new string?[rewindSteps + CheckpointInterval + 2][];
        _buttons = [new(holdMask), new(holdMask)];
        Observer = new(rewindSteps, CheckpointInterval);
        _history = new(rewindSteps, CheckpointInterval, host => host.CaptureCheckpoint(), module.RestorePlay, Step);
    }

    public long EffectiveTick(long current, long requested) =>
        System.Math.Clamp(requested, _history.EarliestInputTick(current), current + 1);

    // Matched held inputs reuse their actual outcome at that step, including any later revision.
    public string? MatchedError(long tick, int seat) => _heldErrors[(int)(tick % _heldErrors.Length)]?[seat];

    // Register even matching samples: subsequent replay must see the same held/released boundary.
    public bool RecordButtons(long tick, int seat, Command command)
    {
        if (_holdMask == 0)
        { return command.Buttons != 0; }
        var history = _buttons[seat];
        ulong predicted = history.At(tick, out var previous);
        history.Record(tick, command.Buttons, command);
        history.PruneBefore(tick - SandboxWire.MaximumPushRewindSteps - CheckpointInterval);
        if ((command.Buttons & ~_holdMask) != 0 || command.Buttons != predicted)
        { return true; }
        return command.Buttons != 0 && previous != null &&
            !SandboxInputFrame.Actions(previous).Where(a => (SandboxInputFrame.Bit(a.Action) & predicted) != 0)
                .SequenceEqual(SandboxInputFrame.Actions(command));
    }

    public void Clear(bool sameWorld = true)
    {
        _history.Clear();
        System.Array.Clear(_heldErrors);
        foreach (var buttons in _buttons)
        { buttons.Clear(); }
        Observer.Reset(sameWorld);
    }

    public IReadOnlyList<string?> Advance(ref SandboxHost host, IReadOnlyList<RequestedInput<Input>> inputs)
    {
        if (Observer.NeedsSeed)
        { Observer.Seed(host.Tick, host.CaptureObservation().State); }
        long head = checked(host.Tick + 1);
        var result = _history.AdvanceBatch(ref host, host.Tick, inputs, ApplyRevision);
        if (_heldErrors.Length != 0)
        {
            for (int i = 0; i < result.Frames.Count; i++)
            { _heldErrors[(int)((result.FirstTick + i) % _heldErrors.Length)] = result.Frames[i].SeatErrors; }
        }
        if (result.FirstTick == head)
        {
            var frame = result.Frames[0];
            Observer.Record(frame.Step, frame.Pushes);
        }
        ReplayedSteps += head - result.FirstTick;
        if (inputs.Count == 0)
        { return []; }
        var errors = new string?[inputs.Count];
        for (int i = 0; i < inputs.Count; ++i)
        {
            var input = inputs[i].Command;
            foreach (var frame in result.Frames)
            {
                if (frame.Results != null && frame.Results.TryGetValue(input, out errors[i]))
                { break; }
            }
            if (input.Actions.Any(action => action.Action is WireAction.SpawnSphere or WireAction.SpawnBox or WireAction.Remove))
            { _history.Clear(); }
        }
        return errors;
    }

    private void ApplyRevision(RollbackAdvance<Frame> revision)
    {
        var observer = Observer.CopyThrough(revision.FirstTick - 1);
        foreach (var frame in revision.Frames)
        { observer.Record(frame.Step, frame.Pushes); }
        Observer = observer;
    }

    private IReadOnlyList<RollbackInput<Input>> WithHeldInputs(long tick, IReadOnlyList<RollbackInput<Input>> inputs)
    {
        List<RollbackInput<Input>>? combined = null;
        for (int seat = 0; seat < _buttons.Length; seat++)
        {
            if (inputs.Any(input => input.Command.Seat == seat))
            { continue; }
            ulong keys = _buttons[seat].At(tick, out var previous) & _holdMask;
            if (keys == 0 || previous == null)
            { continue; }
            var actions = new List<Command>();
            foreach (var button in SandboxInputFrame.Actions(previous))
            {
                if ((SandboxInputFrame.Bit(button.Action) & keys) != 0)
                { actions.Add(button); }
            }
            combined ??= new(inputs);
            combined.Add(new(new(seat, actions), tick, tick));
        }
        return combined ?? inputs;
    }

    private Frame Step(SandboxHost host, IReadOnlyList<RollbackInput<Input>> inputs)
    {
        var applied = _holdMask == 0 ? inputs : WithHeldInputs(host.Tick + 1, inputs);
        foreach (var input in applied)
        {
            foreach (var action in input.Command.Actions)
            {
                SandboxCommand command = action.Action switch
                {
                    WireAction.SpawnSphere or WireAction.SpawnBox => new SpawnBody(
                        action.Action == WireAction.SpawnSphere ? ShapeKind.Sphere : ShapeKind.Box,
                        new Vector3(.45f), new Vector3((int)(host.Submitted % 5) - 2, 4, 0)),
                    WireAction.Remove => new RemoveBody(action.Target),
                    _ => new ApplyImpulse(action.Target, SandboxWire.PushImpulse(action))
                };
                host.Submit(command);
            }
        }
        var step = host.AdvanceTick();
        var pushes = new List<SandboxObserverHistory.Push>();
        Dictionary<Input, string?>? results = inputs.Count == 0 ? null : new(inputs.Count);
        int index = 0;
        string?[]? errors = null;
        for (int i = 0; i < applied.Count; i++)
        {
            var input = applied[i];
            string? firstError = null;
            bool anyApplied = false;
            foreach (var action in input.Command.Actions)
            {
                var outcome = step.Inputs[index++].Result;
                firstError ??= outcome.Error;
                anyApplied |= outcome.Succeeded;
                if (SandboxWire.IsPush(action.Action) && outcome.Succeeded)
                { pushes.Add(new(input.Command.Seat, action.Target, input.AppliedTick, input.ReceivedTick)); }
            }
            string? error = anyApplied ? null : firstError;
            if (i < inputs.Count)
            { results!.Add(input.Command, error); }
            if (_holdMask != 0 && (error != null || errors != null))
            { (errors ??= new string?[_buttons.Length])[input.Command.Seat] = error; }
        }
        return new(step, pushes, results, errors);
    }
}
