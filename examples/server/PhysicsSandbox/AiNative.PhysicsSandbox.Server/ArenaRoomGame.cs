using System;
using System.Collections.Generic;
using AiNative.Physics;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
using AiNative.Server.Rooms;
using Google.Protobuf;

namespace AiNative.PhysicsSandbox.Server;

public sealed class ArenaRoomGame : IRealtimeMatchGame
{
    private sealed record Stick(int Seat, int X, int Z, bool Jump = false, bool Forfeit = false);
    private ArenaSimulation _world;
    private readonly FixedStepRollback<ArenaSimulation, ArenaCheckpoint, Stick, IReadOnlyList<ArenaTraceWriter.Sample>?> _rollback;
    private readonly ArenaRoomTrace? _trace;
    private readonly TargetStepInputQueue<Stick> _inputs;
    private readonly int _window;

    public ArenaRoomGame(IPhysicsWorldFactory physics, IReadOnlyList<int> seats, ulong seed, SandboxRoomSettings settings,
        (ArenaTraceWriter Writer, Guid Room)? trace = null, int workerThreads = 0)
    {
        _window = settings.RewindSteps;
        _world = ArenaSimulation.Create(physics, seats, seed, settings.Arena, workerThreads);
        _inputs = new(seats, SandboxInputFrame.MaximumLead, SandboxInputFrame.MoveMask,
            (previous, current) => previous.X == current.X && previous.Z == current.Z);
        if (trace is { } destination)
        {
            _trace = new ArenaRoomTrace(destination.Writer, destination.Room);
        }
        _rollback = new(_window, 6, world => world.Capture(), state => ArenaSimulation.Restore(physics, state), Advance);
    }

    public long Tick => _world.Tick;
    public bool Paused => false;
    public long ReplayedSteps { get; private set; }
    // 决胜步在回算窗口内仍可被迟到输入改写，离开窗口后才确认比赛结果。
    public string? FinishReason => _world.OutcomeTick is long outcome && Tick - outcome >= _window
        ? (_world.WinnerSeat < 0 ? "GameDraw" : "GameWon") : null;

    public ByteString Capture()
    {
        var frame = SandboxWire.CreateWorld(_world.Bodies, 1, false, prediction: true);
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
        if (!command.HasButtons)
        { complete("InvalidMessage", null); return; }
        // request 的 ExpectedTick 是客户端已见的权威步。目标步独立来自采样，席位来自认证后的房间绑定。
        var stick = new Stick(seat, command.StickX, command.StickZ, (command.Buttons & SandboxInputFrame.JumpMask) != 0);
        _inputs.Submit(seat, Tick, command.TargetTick, command.Buttons, stick, complete);
    }

    public void Step()
    {
        long next = checked(Tick + 1);
        var result = _inputs.Advance(ref _world, Tick, _rollback);
        ReplayedSteps += next - result.FirstTick;
        if (_trace != null)
        {
            for (int i = 0; i < result.Frames.Count; i++)
            {
                _trace.Record(result.FirstTick + i, ReplayedSteps, result.Frames[i]!);
            }
            _trace.PublishThrough(Tick - _window);
        }
    }

    private IReadOnlyList<ArenaTraceWriter.Sample>? Advance(ArenaSimulation world, IReadOnlyList<RollbackInput<Stick>> changes)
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
        return _trace == null ? null : ArenaRoomTrace.Capture(world);
    }

    public void DisconnectSeat(int seat) => _inputs.ResetSeat(seat, Tick, new Stick(seat, 0, 0), "RoomNotRunning");
    public void ForfeitSeat(int seat) => _inputs.ResetSeat(seat, Tick, new Stick(seat, 0, 0, Forfeit: true), "RoomNotRunning");
    public void CancelPending(string reason) => _inputs.ResetAll(Tick, seat => new Stick(seat, 0, 0), reason);

    public void Dispose()
    {
        // 房间已结束，不再接收修订。保留最后一个窗口的最终采样。
        _trace?.PublishThrough(Tick);
        _world.Dispose();
    }
}
