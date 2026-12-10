using System;
using System.Collections.Generic;
using AiNative.Hosting;
using AiNative.Physics;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
using AiNative.Server.Rooms;
using Google.Protobuf;

namespace AiNative.PhysicsSandbox.Server;

public sealed class ArenaRoomGame : IRealtimeMatchGame
{
    private sealed record Stick(int Seat, int X, int Z, bool Jump = false, bool Forfeit = false);
    private sealed record Pending(Stick Stick, long Target, long Sequence, Action<string?, long?> Complete);
    private sealed class SeatInput
    {
        public readonly ButtonInputHistory<Stick> History = new(SandboxInputFrame.MoveMask);
        public long LastTarget;
        public long FirstAfterDisconnect;
    }

    private ArenaSimulation _world;
    private readonly FixedStepRollback<ArenaSimulation, ArenaCheckpoint, Stick, long> _rollback;
    private readonly Dictionary<int, SeatInput> _seats = [];
    private readonly List<Pending> _pending = [];
    private readonly List<RequestedInput<Stick>> _seatChanges = [];
    private readonly int _window;
    private long _sequence;

    public ArenaRoomGame(IPhysicsWorldFactory physics, IReadOnlyList<int> seats, ulong seed, SandboxRoomSettings settings,
        Action<ArenaSimulation, long>? observeStep = null)
    {
        _window = settings.PushRewindSteps;
        _world = ArenaSimulation.Create(physics, seats, seed, settings.Arena);
        foreach (int seat in seats)
        { _seats.Add(seat, new SeatInput()); }
        long head = 0, repeated = 0;
        long AdvanceObserved(ArenaSimulation world, IReadOnlyList<RollbackInput<Stick>> inputs)
        {
            long tick = Advance(world, inputs);
            if (tick <= head)
            { repeated++; }
            head = Math.Max(head, tick);
            observeStep!(world, repeated);
            return tick;
        }
        _rollback = new(_window, 6, world => world.Capture(), state => ArenaSimulation.Restore(physics, state),
            observeStep == null ? Advance : AdvanceObserved);
    }

    public long Tick => _world.Tick;
    public bool Paused => false;
    public long ReplayedSteps { get; private set; }
    public string? FinishReason => _world.OutcomeTick is long outcome && Tick - outcome >= _window
        ? (_world.WinnerSeat < 0 ? "GameDraw" : "GameWon") : null;

    public ByteString Capture()
    {
        var frame = SandboxWire.CreateWorld(_world.Bodies, 1, false, prediction: true, arena: true);
        foreach (var player in _world.Players)
        {
            frame.Players.Add(new ArenaSeat
            {
                Seat = player.Seat,
                BodyId = player.BodyId,
                Lives = player.Lives,
                StickX = player.StickX,
                StickZ = player.StickZ,
                NextJumpTick = player.NextJumpTick
            });
        }
        if (FinishReason != null)
        { frame.WinnerSeat = _world.WinnerSeat; }
        return frame.ToByteString();
    }

    public void Submit(RoomInput request, int seat, Action<string?, long?> complete)
    {
        var command = SandboxWire.ReadCommand(request.Payload);
        if (command.Generation != 1 || request.ExpectedTick > Tick)
        { complete("StaleWorld", null); return; }
        if (!_seats.TryGetValue(seat, out var input) || !command.HasButtons ||
            (command.Buttons & ~SandboxInputFrame.ArenaMask) != 0)
        { complete("InvalidMessage", null); return; }
        if (command.TargetTick <= input.LastTarget || command.TargetTick - Tick > SandboxInputFrame.MaximumLead)
        { complete("InvalidInputTick", null); return; }
        input.LastTarget = command.TargetTick;
        var stick = new Stick(seat, command.StickX, command.StickZ, (command.Buttons & SandboxInputFrame.JumpMask) != 0);
        _pending.Add(new(stick, Math.Max(input.FirstAfterDisconnect, command.TargetTick), ++_sequence, complete));
    }

    public void Step()
    {
        long next = checked(Tick + 1);
        var due = _pending.FindAll(item => item.Target <= next);
        _pending.RemoveAll(item => item.Target <= next);
        // Room membership changes take effect at the next step, and survive a later physics replay.
        var changes = _seatChanges;
        foreach (var item in due)
        {
            var history = _seats[item.Stick.Seat].History;
            long target = Math.Max(item.Target, _rollback.EarliestInputTick(Tick));
            history.At(target, out var previous);
            if (item.Stick.Jump || (previous?.X ?? 0) != item.Stick.X || (previous?.Z ?? 0) != item.Stick.Z)
            { changes.Add(new(item.Stick, target)); }
            history.Record(target, SandboxInputFrame.MoveMask, item.Stick);
        }
        var result = _rollback.AdvanceBatch(ref _world, Tick, changes);
        ReplayedSteps += next - result.FirstTick;
        changes.Clear();
        foreach (var seat in _seats.Values)
        { seat.History.PruneBefore(next - _window); }
        foreach (var item in due)
        { item.Complete(null, item.Sequence); }
    }

    private static long Advance(ArenaSimulation world, IReadOnlyList<RollbackInput<Stick>> changes)
    {
        int jumpingSeats = 0;
        foreach (var change in changes)
        {
            var stick = change.Command;
            if (stick.Forfeit)
            { world.Forfeit(stick.Seat); }
            else
            {
                world.SetStick(stick.Seat, stick.X, stick.Z);
                if (stick.Jump)
                { jumpingSeats |= 1 << stick.Seat; }
            }
        }
        world.Step(jumpingSeats);
        return world.Tick;
    }

    public void DisconnectSeat(int seat) => StopInput(seat, false, "RoomNotRunning");
    public void ForfeitSeat(int seat) => StopInput(seat, true, "RoomNotRunning");

    private void StopInput(int seat, bool forfeit, string reason)
    {
        var cancelled = _pending.FindAll(item => item.Stick.Seat == seat);
        _pending.RemoveAll(item => item.Stick.Seat == seat);
        foreach (var item in cancelled)
        { item.Complete(reason, null); }
        var state = _seats[seat];
        long next = Tick + 1;
        var released = new Stick(seat, 0, 0, Forfeit: forfeit);
        state.History.Record(next, 0, released);
        state.FirstAfterDisconnect = next;
        state.LastTarget = 0;
        _seatChanges.Add(new(released, next));
    }

    public void CancelPending(string reason)
    {
        foreach (int seat in _seats.Keys)
        { StopInput(seat, false, reason); }
    }

    public void Dispose() => _world.Dispose();
}
