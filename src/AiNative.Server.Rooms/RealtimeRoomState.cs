using System;
using AiNative.Server.Protocol.Messages;
using Google.Protobuf;

namespace AiNative.Server.Rooms;

internal sealed class RealtimeRoomState(TwoPlayerRoom room, RoomRoute route, Func<IRealtimeRoomGame> create,
    Action frameReady, TimeProvider clock, int ticksPerSecond, int snapshotIntervalTicks)
    : TwoPlayerRoomState(room, route, ByteString.Empty, clock)
{
    private IRealtimeRoomGame? _game;
    private long _previousTime;
    // Elapsed clock ticks multiplied by ticksPerSecond. One full step costs TimestampFrequency units.
    // Carry the integer remainder so extra mailbox polls cannot lose fractions of a step.
    private Int128 _stepProgress;
    private bool ShouldStep => _game is { Paused: false } && Status == "Running" && ControlAvailable;

    protected override ByteString StartGame()
    {
        _game = create();
        return _game.Capture();
    }

    protected override void DisposeGame() => _game?.Dispose();

    protected override TimeSpan NextWake(TimeSpan deadline) =>
        ShouldStep ? TimeSpan.FromSeconds(Math.Max(0.001,
            (double)(Clock.TimestampFrequency - _stepProgress) / Clock.TimestampFrequency / ticksPerSecond)) : deadline;

    private void ResetClock()
    {
        _previousTime = Clock.GetTimestamp();
        _stepProgress = 0;
    }

    protected override void Pump()
    {
        if (!ShouldStep)
        { return; }
        long now = Clock.GetTimestamp();
        _stepProgress += (Int128)(now - _previousTime) * ticksPerSecond;
        _previousTime = now;
        for (int steps = 0; steps < 4 && _stepProgress >= Clock.TimestampFrequency; steps++)
        {
            _stepProgress -= Clock.TimestampFrequency;
            _game!.Step();
            if (_game.Tick % snapshotIntervalTicks == 0)
            { Publish(); }
        }
    }

    private void Publish()
    {
        PublishFrame(_game!.Tick, _game.Capture());
        frameReady();
    }

    protected override void ControlChanging(bool available)
    {
        if (!available)
        { _game?.CancelPending("ControlUnavailable"); }
        if (ControlAvailable != available)
        { ResetClock(); }
    }

    protected override void RunningChanged()
    {
        if (!ShouldStep)
        { _game!.CancelPending("RoomNotRunning"); }
        ResetClock();
        Publish();
    }

    protected override RoomCommandReply? Apply(RoomInput request, int seat, Action<RoomCommandReply> complete)
    {
        _game!.Submit(request, seat, (error, input) =>
        {
            if (error == null)
            { RecordActivity(); }
            if (!input.HasValue && error == null)
            {
                ResetClock();
                Publish();
            }
            complete(new RoomCommandReply(request.RequestId, request.RequestSequence, error ?? "Ok",
                true, input, _game.Tick, error == null, error, Revision));
        });
        return null;
    }
}
