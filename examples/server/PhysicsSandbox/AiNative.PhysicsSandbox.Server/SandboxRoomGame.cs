using System;
using System.Collections.Generic;
using System.Text.Json;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.PhysicsSandbox.Hosting;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
using AiNative.Server.Rooms;
using Google.Protobuf;
using SandboxAction = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action;

namespace AiNative.PhysicsSandbox.Server;

public sealed class SandboxRoomGame(PhysicsSandboxModule module, JsonElement configuration, ulong seed,
    SandboxRoomSettings? settings = null, ulong heldPushButtons = SandboxInputFrame.HoldMask) : IRealtimeRoomGame
{
    private sealed record Pending(Command Command, int Seat, long Due, long Sequence, Action<string?, long?> Complete);
    // Frames clamped to one step may share the result of the same held input.
    private sealed class Evaluation(Pending item, long? tick)
    {
        public Pending Item { get; } = item;
        public long? Tick { get; } = tick;
        public bool Apply { get; set; } = true;
        public int InputIndex { get; set; } = -1;
    }

    private SandboxHost _host = module.CreatePlay(configuration, seed);
    private readonly SandboxPushHistory _history = new(module, (settings ?? SandboxRoomSettings.Default).PushRewindSteps, heldPushButtons);
    private readonly List<Pending> _pending = [];
    private readonly long[] _lastTarget = new long[2];
    private ulong _generation = 1;
    private long _sequence;
    public long Tick => _host.Tick;
    public long ReplayedSteps => _history.ReplayedSteps;
    public bool Paused { get; private set; }

    public ByteString Capture()
    {
        var world = SandboxWire.CreateWorld(_host.CaptureObservation().State, _generation, Paused, prediction: true);
        if (!Paused)
        { _history.Observer.Write(world); }
        return world.ToByteString();
    }

    public void Step()
    {
        long next = checked(Tick + 1);
        if (_pending.Count == 0 || !_pending.Exists(input => input.Due <= next))
        {
            _history.Advance(ref _host, []);
            return;
        }
        var due = _pending.FindAll(input => input.Due <= next);
        _pending.RemoveAll(input => input.Due <= next);
        var evaluations = new Evaluation[due.Count];
        Dictionary<(int, long), Evaluation>? sameStep = _history.PredictsHeldButtons && due.Count > 1 ? new() : null;
        for (int i = 0; i < due.Count; i++)
        { evaluations[i] = Evaluate(due[i], next, sameStep); }

        var inputs = new List<RequestedInput<SandboxPushHistory.Input>>(due.Count);
        foreach (var evaluation in evaluations)
        {
            if (!evaluation.Apply || evaluation.InputIndex >= 0)
            { continue; }
            var actions = new List<Command>(SandboxInputFrame.Actions(evaluation.Item.Command));
            evaluation.InputIndex = inputs.Count;
            inputs.Add(new(new(evaluation.Item.Seat, actions), evaluation.Tick));
        }
        var errors = _history.Advance(ref _host, inputs);
        for (int i = 0; i < due.Count; i++)
        {
            var evaluation = evaluations[i];
            string? error = evaluation.InputIndex >= 0 ? errors[evaluation.InputIndex] : null;
            if (evaluation.InputIndex < 0 && evaluation.Item.Command.Buttons != 0 && evaluation.Tick is long tick)
            { error = _history.MatchedError(tick, evaluation.Item.Seat); }
            due[i].Complete(error, due[i].Sequence);
        }
    }

    private Evaluation Evaluate(Pending item, long next, Dictionary<(int, long), Evaluation>? sameStep)
    {
        var command = item.Command;
        if (!command.HasButtons)
        { return new(item, command.HasPushTick ? command.PushTick : null); }

        bool boundary = SandboxInputFrame.Has(command, SandboxAction.SpawnBox) ||
            SandboxInputFrame.Has(command, SandboxAction.SpawnSphere) || SandboxInputFrame.Has(command, SandboxAction.Remove);
        long tick = _history.EffectiveTick(Tick, boundary ? next : command.TargetTick);
        var evaluation = new Evaluation(item, tick) { Apply = _history.RecordButtons(tick, item.Seat, command) };
        if (sameStep == null)
        { return evaluation; }

        var key = (item.Seat, tick);
        if (sameStep.TryGetValue(key, out var previous))
        {
            if (!evaluation.Apply && command.Buttons != 0)
            { return previous; }
            // A different frame replaces the implicit held input on this step. Execute that input
            // explicitly in its original slot so earlier matches keep their own physics and outcome.
            if (evaluation.Apply && previous.Item.Command.Buttons != 0)
            { previous.Apply = true; }
        }
        sameStep[key] = evaluation;
        return evaluation;
    }

    public void Submit(RoomInput request, int seat, Action<string?, long?> complete)
    {
        var command = SandboxWire.ReadCommand(request.Payload);
        if (command.Action == SandboxAction.StartMatch || (command.Buttons & SandboxInputFrame.ArenaMask) != 0)
        { complete("InvalidMessage", null); return; }
        if (command.Generation != _generation || request.ExpectedTick > Tick)
        { complete("StaleWorld", null); return; }
        SandboxAction control = command.Action;
        if (command.HasButtons)
        {
            foreach (var action in SandboxInputFrame.Actions(command))
            { if (SandboxInputFrame.IsControl(action.Action)) { control = action.Action; } }
        }
        if (SandboxInputFrame.IsControl(control))
        {
            if (seat != 0)
            { complete("HostOnly", null); return; }
            CancelPending("RoomNotRunning");
            if (control == SandboxAction.Restart)
            {
                var next = module.CreatePlay(configuration, seed);
                _host.Dispose();
                _host = next;
                _sequence = 0;
                _generation++;
                _history.Clear(sameWorld: false);
            }
            Paused = control == SandboxAction.Pause;
            complete(null, null);
            return;
        }
        if (Paused)
        { complete("WorldPaused", null); return; }
        long nextTick = checked(Tick + 1);
        if (command.HasButtons)
        {
            if (command.TargetTick - Tick > SandboxInputFrame.MaximumLead || command.TargetTick <= _lastTarget[seat])
            { complete("InvalidInputTick", null); return; }
            if (_pending.Count >= MultiplayerCodec.MaximumPipelinedCommands * 2)
            { complete("InputWindowFull", null); return; }
            _lastTarget[seat] = command.TargetTick;
        }
        _pending.Add(new(command, seat, command.HasButtons ? command.TargetTick : nextTick, checked(++_sequence), complete));
    }

    public void CancelPending(string reason)
    {
        foreach (var item in _pending)
        { item.Complete(reason, null); }
        _pending.Clear();
        Array.Clear(_lastTarget);
        _history.Clear();
    }

    public void Dispose()
    {
        CancelPending("RoomLost");
        _host.Dispose();
    }
}
