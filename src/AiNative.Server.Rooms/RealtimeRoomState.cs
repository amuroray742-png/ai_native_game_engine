using System;
using System.Collections.Generic;
using AiNative.Server.Protocol.Messages;
using Google.Protobuf;

namespace AiNative.Server.Rooms;

internal sealed class RealtimeRoomState(PlayerRoom room, RoomRoute route, Func<IReadOnlyList<int>, IRealtimeRoomGame> create,
    Action frameReady, TimeProvider clock, int ticksPerSecond, int snapshotIntervalTicks, RoomOptions? matchOptions = null)
    : PlayerRoomState(room, route, ByteString.Empty, clock, matchOptions)
{
    private IRealtimeRoomGame? _game;
    private long _previousTime;
    private bool _closing;
    // Elapsed clock ticks multiplied by ticksPerSecond. One full step costs TimestampFrequency units.
    // Carry the integer remainder so extra mailbox polls cannot lose fractions of a step.
    private Int128 _stepProgress;
    private bool ShouldStep => _game is { Paused: false } && Status == "Running" && ControlAvailable;

    protected override ByteString StartGame()
    {
        _game = create(ActiveSeats());
        return _game.Capture();
    }

    protected override void SeatDisconnected(int seat) => (_game as IRealtimeMatchGame)?.DisconnectSeat(seat);
    protected override void SeatForfeited(int seat) => (_game as IRealtimeMatchGame)?.ForfeitSeat(seat);
    protected override void MembershipChanged() => frameReady();

    protected override void DisposeGame()
    {
        _closing = true;
        try
        { _game?.CancelPending("RoomLost"); }
        finally { _game?.Dispose(); }
    }

    protected override TimeSpan NextWake(TimeSpan deadline) =>
        ShouldStep ? TimeSpan.FromSeconds(Math.Min(deadline.TotalSeconds, Math.Max(0.001,
            (double)(Clock.TimestampFrequency - _stepProgress) / Clock.TimestampFrequency / ticksPerSecond))) : deadline;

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
            if (_game is IRealtimeMatchGame { FinishReason: string reason })
            {
                FinishGame(reason);
                _game.CancelPending("RoomNotRunning");
                Publish();
                break;
            }
            if (_game.Paused)
            {
                // A deferred command waiting for another step would also block the next resume request.
                _game.CancelPending("RoomNotRunning");
                ResetClock();
                Publish();
                break;
            }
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
        IRealtimeRoomGame game = _game!;
        bool wasPaused = game.Paused;
        bool submitting = true;
        (string? Error, long? Input)? immediate = null;
        bool settled = false;
        try
        { game.Submit(request, seat, ReceiveResult); }
        catch
        {
            // A failing Submit has an unknown outcome. Cleanup must not turn a retained callback into a receipt.
            settled = true;
            throw;
        }
        submitting = false;
        if (immediate is { } result)
        { Settle(result.Error, result.Input); }
        return null;

        void ReceiveResult(string? error, long? input)
        {
            if (settled)
            { return; }
            settled = true;
            if (submitting)
            { immediate = (error, input); }
            else
            { Settle(error, input); }
        }

        void Settle(string? error, long? input)
        {
            if (!_closing && error == null)
            {
                RecordActivity();
                if (!input.HasValue || (wasPaused && !game.Paused))
                {
                    ResetClock();
                    Publish();
                }
            }
            long? tick = _closing && error != null ? Tick : game.Tick;
            complete(new RoomCommandReply(request.RequestId, request.RequestSequence, error ?? "Ok",
                true, input, tick, error == null, error, Revision));
        }
    }
}
