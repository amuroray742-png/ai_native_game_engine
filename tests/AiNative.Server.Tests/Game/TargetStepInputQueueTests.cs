using System;
using System.Collections.Generic;
using System.Linq;
using AiNative.Server.Rooms;
using Xunit;

namespace AiNative.Server.Tests.Game;

public sealed class TargetStepInputQueueTests
{
    private const ulong Move = 1, Jump = 2;
    private sealed record Input(int Seat, int Axis, bool Jump = false);
    private sealed class World : IDisposable
    {
        internal long Tick;
        internal List<(long Tick, Input Input)> Applied = [];
        internal World Copy() => new() { Tick = Tick, Applied = [.. Applied] };
        public void Dispose() { }
    }

    private sealed class Match
    {
        internal World World = new();
        internal readonly TargetStepInputQueue<Input> Queue = new([0, 1], 12, Move, (a, b) => a.Axis == b.Axis);
        internal readonly List<(string? Error, long? Sequence)> Receipts = [];
        internal int Restores;
        internal bool FailRestore;
        private readonly FixedStepRollback<World, World, Input, long> _rollback;

        internal Match(int window = 12)
        {
            _rollback = new(window, 2, world => world.Copy(), saved =>
            {
                if (FailRestore)
                {
                    throw new InvalidOperationException();
                }
                Restores++;
                return saved.Copy();
            }, (world, changes) =>
            {
                world.Tick++;
                foreach (var change in changes)
                {
                    world.Applied.Add((world.Tick, change.Command));
                }
                return world.Tick;
            });
        }

        internal void Submit(long target, Input input)
        {
            ulong buttons = (input.Axis == 0 ? 0 : Move) | (input.Jump ? Jump : 0);
            Queue.Submit(input.Seat, World.Tick, target, buttons, input,
                (error, sequence) => Receipts.Add((error, sequence)));
        }

        internal void RunTo(long tick)
        {
            while (World.Tick < tick)
            {
                Queue.Advance(ref World, World.Tick, _rollback);
            }
        }
    }

    [Fact]
    public void UnchangedLateSampleSkipsReplayAndTwoLateSeatsShareOneRestore()
    {
        var room = new Match();
        room.Submit(3, new Input(0, 5, Jump: true));
        room.RunTo(2);
        Assert.Empty(room.Receipts);
        room.RunTo(8);
        room.Submit(5, new Input(0, 5));
        room.RunTo(9);
        Assert.Equal(0, room.Restores);
        Assert.Single(room.World.Applied);

        room.Submit(6, new Input(0, -5));
        room.Submit(4, new Input(1, 0, Jump: true));
        room.RunTo(10);
        Assert.Equal(1, room.Restores);
        Assert.Equal(new[] { (3L, new Input(0, 5, true)), (4L, new Input(1, 0, true)), (6L, new Input(0, -5)) },
            room.World.Applied);
        Assert.Equal(new long?[] { 1, 2, 3, 4 }, room.Receipts.Select(receipt => receipt.Sequence));
        Assert.All(room.Receipts, receipt => Assert.Null(receipt.Error));
    }

    [Fact]
    public void DisconnectCancelsOneSeatAndReconnectCannotChangeAPreDisconnectStep()
    {
        var room = new Match();
        room.Submit(1, new Input(0, 5));
        room.RunTo(3);
        room.Submit(9, new Input(0, 8));
        room.Submit(5, new Input(1, 7));
        room.Queue.ResetSeat(0, room.World.Tick, new Input(0, 0), "Disconnected");
        room.RunTo(6);
        room.Submit(1, new Input(0, -5));
        room.RunTo(10);
        Assert.Equal(new[] { (1L, new Input(0, 5)), (4L, new Input(0, 0)), (4L, new Input(0, -5)),
            (5L, new Input(1, 7)) }, room.World.Applied);
        Assert.Equal(new (string?, long?)[] { (null, 1), ("Disconnected", null), (null, 3), (null, 4) }, room.Receipts);
    }

    [Fact]
    public void WindowClampsMultipleInputsToOneStepAndKeepsEachPulse()
    {
        var room = new Match(window: 3);
        room.RunTo(8);
        room.Submit(1, new Input(0, 3, true));
        room.Submit(2, new Input(0, 3));
        room.Submit(3, new Input(0, 3, true));
        room.RunTo(9);
        Assert.Equal(new[] { (6L, new Input(0, 3, true)), (6L, new Input(0, 3, true)) }, room.World.Applied);
        Assert.Equal(3, room.Receipts.Count);
        Assert.Equal(1, room.Restores);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedReplayRetainsDueAndFutureInputsForRoomFaultOrRetry(bool close)
    {
        var room = new Match();
        room.RunTo(6);
        room.Submit(3, new Input(0, 1));
        room.Submit(9, new Input(1, -1));
        room.FailRestore = true;
        Assert.Throws<InvalidOperationException>(() => room.RunTo(7));
        Assert.Equal(6, room.World.Tick);
        Assert.Empty(room.Receipts);
        if (close)
        {
            room.Queue.ResetAll(room.World.Tick, seat => new Input(seat, 0), "RoomLost");
            Assert.Equal(new (string?, long?)[] { ("RoomLost", null), ("RoomLost", null) }, room.Receipts);
            return;
        }
        room.FailRestore = false;
        room.RunTo(10);
        Assert.Equal(new[] { (3L, new Input(0, 1)), (9L, new Input(1, -1)) }, room.World.Applied);
        Assert.Equal(new (string?, long?)[] { (null, 1), (null, 2) }, room.Receipts);
    }
}
