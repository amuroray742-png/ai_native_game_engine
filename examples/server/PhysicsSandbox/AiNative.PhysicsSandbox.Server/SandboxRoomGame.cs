using System;
using System.Numerics;
using System.Text.Json;
using AiNative.GridGame.Server;
using AiNative.Physics;
using AiNative.PhysicsSandbox.Hosting;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using Google.Protobuf;
using SandboxAction = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action;

namespace AiNative.PhysicsSandbox.Server;

public sealed class SandboxRoomGame(PhysicsSandboxModule module, JsonElement configuration, ulong seed) : IRealtimeRoomGame
{
    private SandboxHost _host = module.CreatePlay(configuration, seed);
    private ulong _generation = 1;
    // Delivery serializes submissions until the previous command has a definitive receipt.
    private Action<string?, long?>? _onApplied;
    private SandboxCommand? _pending;
    public long Tick => _host.Tick;
    public bool Paused { get; private set; }

    public ByteString Capture() => SandboxWire.EncodeWorld(_host.CaptureObservation().State, _generation, Paused);

    public void Step()
    {
        if (_pending != null)
        { _host.Submit(_pending); _pending = null; }
        var step = _host.AdvanceTick();
        if (_onApplied != null)
        {
            var input = step.Inputs[0];
            var complete = _onApplied;
            _onApplied = null;
            complete(input.Result.Error, input.Sequence);
        }
    }

    public void Submit(GridRoomRequest request, int seat, Action<string?, long?> complete)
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
            SandboxAction.PushX => new ApplyImpulse(command.Target, Vector3.UnitX),
            SandboxAction.PushY => new ApplyImpulse(command.Target, Vector3.UnitY),
            SandboxAction.Remove => new RemoveBody(command.Target),
            _ => throw new InvalidOperationException("Unrecognized validated action.")
        };
        _pending = input;
        _onApplied = complete;
    }

    public void CancelPending(string reason)
    {
        var complete = _onApplied;
        _pending = null;
        _onApplied = null;
        complete?.Invoke(reason, null);
    }

    public void Dispose()
    {
        CancelPending("RoomLost");
        _host.Dispose();
    }
}
