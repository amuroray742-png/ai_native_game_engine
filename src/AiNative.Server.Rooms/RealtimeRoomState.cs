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
    private readonly RoomStepClock _steps = new(clock);
    private bool _closing;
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
        ShouldStep ? _steps.NextWake(ticksPerSecond, deadline) : deadline;

    protected override void Pump()
    {
        if (!ShouldStep)
        { return; }
        int due = _steps.TakeDueSteps(ticksPerSecond);
        for (int step = 0; step < due; step++)
        {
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
                // 若允许暂停状态下的命令等下一步结算，就会连下一条恢复请求也一起堵住。
                _game.CancelPending("RoomNotRunning");
                _steps.Reset();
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
        { _steps.Reset(); }
    }

    protected override void RunningChanged()
    {
        if (!ShouldStep)
        { _game!.CancelPending("RoomNotRunning"); }
        _steps.Reset();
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
            // Submit 抛错时执行结果未知。清理阶段不能把已保留的回调转成正常回执。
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
                    _steps.Reset();
                    Publish();
                }
            }
            long? tick = _closing && error != null ? Tick : game.Tick;
            complete(new RoomCommandReply(request.RequestId, request.RequestSequence, error ?? "Ok",
                true, input, tick, error == null, error, Revision));
        }
    }
}
