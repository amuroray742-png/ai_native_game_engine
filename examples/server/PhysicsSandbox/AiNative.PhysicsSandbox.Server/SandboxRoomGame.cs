using System;
using System.Numerics;
using System.Text.Json;
using AiNative.Physics;
using AiNative.PhysicsSandbox.Hosting;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.Server.Rooms;
using Google.Protobuf;
using SandboxAction = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action;

namespace AiNative.PhysicsSandbox.Server;

public sealed class SandboxRoomGame(PhysicsSandboxModule module, JsonElement configuration, ulong seed,
    SandboxRoomSettings? settings = null) : IRealtimeRoomGame
{
    private SandboxHost _host = module.CreatePlay(configuration, seed);
    private readonly SandboxPushHistory _history = new(module, (settings ?? SandboxRoomSettings.Default).PushRewindSteps);
    private ulong _generation = 1;
    // Delivery serializes submissions until the previous command has a definitive receipt.
    private Action<string?, long?>? _onApplied;
    private SandboxCommand? _pending;
    private long? _pushTick;
    private int _seat;
    public long Tick => _host.Tick;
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
        // Receipts keep their unique arrival-order sequence even when inputs execute in another order.
        long sequence = checked(_host.Submitted + 1);
        string? error = _history.Advance(ref _host, _pending, _pushTick, _seat);
        _pending = null;
        _pushTick = null;
        if (_onApplied != null)
        {
            var complete = _onApplied;
            _onApplied = null;
            complete(error, sequence);
        }
    }

    public void Submit(RoomInput request, int seat, Action<string?, long?> complete)
    {
        var command = SandboxWire.ReadCommand(request.Payload);
        if (command.Generation != _generation || request.ExpectedTick > Tick)
        { complete("StaleWorld", null); return; }

        if (command.Action is SandboxAction.Pause or SandboxAction.Resume or SandboxAction.Restart)
        {
            if (seat != 0)
            { complete("HostOnly", null); return; }
            if (command.Action == SandboxAction.Restart)
            {
                var next = module.CreatePlay(configuration, seed);
                _host.Dispose();
                _host = next;
                _generation++;
            }
            Paused = command.Action == SandboxAction.Pause;
            _history.Clear(sameWorld: command.Action != SandboxAction.Restart);
            complete(null, null);
            return;
        }
        if (Paused)
        { complete("WorldPaused", null); return; }
        if (_onApplied != null)
        { throw new InvalidOperationException("An input is already pending."); }

        var position = new Vector3((int)(_host.Submitted % 5) - 2, 4, 0);
        SandboxCommand input = command.Action switch
        {
            SandboxAction.SpawnSphere => new SpawnBody(ShapeKind.Sphere, new Vector3(.45f), position),
            SandboxAction.SpawnBox => new SpawnBody(ShapeKind.Box, new Vector3(.45f), position),
            var action when SandboxWire.IsPush(action) => new ApplyImpulse(command.Target, SandboxWire.PushImpulse(command)),
            SandboxAction.Remove => new RemoveBody(command.Target),
            _ => throw new InvalidOperationException("Unrecognized validated action.")
        };
        _pending = input;
        _seat = seat;
        _pushTick = command.HasPushTick ? command.PushTick : null;
        _onApplied = complete;
    }

    public void CancelPending(string reason)
    {
        var complete = _onApplied;
        _pending = null;
        _pushTick = null;
        _history.Clear();
        _onApplied = null;
        complete?.Invoke(reason, null);
    }

    public void Dispose()
    {
        CancelPending("RoomLost");
        _host.Dispose();
    }
}
