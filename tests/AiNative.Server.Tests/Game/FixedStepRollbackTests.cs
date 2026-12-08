using System;
using System.Collections.Generic;
using AiNative.Server.Rooms;
using Xunit;

namespace AiNative.Server.Tests.Game;

public sealed class FixedStepRollbackTests
{
    private sealed record Move(int Speed);
    private sealed class World(int position = 0, int speed = 0) : IDisposable
    {
        internal int Position = position, Speed = speed;
        internal bool Disposed;
        public void Dispose() => Disposed = true;
    }

    [Theory]
    [InlineData(0, 5, 3)]
    [InlineData(2, 3, 9)]
    [InlineData(8, 1, 15)]
    public void WindowControlsTheFirstAffectedStepAndZeroSkipsCheckpoints(int window, int applied, int position)
    {
        int captures = 0;
        var history = new FixedStepRollback<World, (int Position, int Speed), Move, int>(window, 2,
            w => { ++captures; return (w.Position, w.Speed); }, state => new World(state.Position, state.Speed), Step);
        var world = new World();
        for (int tick = 0; tick < 4; ++tick)
        { history.Advance(ref world, tick, null); }
        var revision = history.Advance(ref world, 4, new Move(3), 1);
        Assert.Equal(applied, revision.InputTick);
        Assert.Equal(position, world.Position);
        Assert.Equal(window > 0, captures > 0);
        history.Clear();
        var next = history.Advance(ref world, 5, new Move(1), 1);
        Assert.Equal(6, next.InputTick);
        Assert.Equal(position + 1, world.Position);
        world.Dispose();
    }

    [Theory]
    [InlineData("restore")]
    [InlineData("step")]
    [InlineData("revision")]
    public void FailedReplayLeavesTheOriginalUsableAndRetryAppliesOnce(string failure)
    {
        bool inject = false;
        World? candidate = null;
        var history = new FixedStepRollback<World, (int X, int V), Move, int>(8, 2,
            w => (w.Position, w.Speed), state =>
            {
                if (inject && failure == "restore")
                { throw new InvalidOperationException(); }
                return candidate = new World(state.X, state.V);
            }, (w, moves) =>
            {
                if (inject && failure == "step")
                { throw new InvalidOperationException(); }
                return Step(w, moves);
            });
        var original = new World();
        var current = original;
        history.Advance(ref current, 0, new Move(2));
        history.Advance(ref current, 1, null);
        inject = true;
        Assert.Throws<InvalidOperationException>(() => history.Advance(ref current, 2, new Move(5), 1,
            _ => { if (failure == "revision") { throw new InvalidOperationException(); } }));
        Assert.Same(original, current);
        Assert.Equal(4, current.Position);
        Assert.False(current.Disposed);
        if (candidate != null)
        { Assert.True(candidate.Disposed); }
        inject = false;
        var revision = history.Advance(ref current, 2, new Move(5), 1);
        Assert.True(original.Disposed);
        Assert.Equal(new[] { 5, 10, 15 }, revision.Frames);
        Assert.Equal(15, current.Position);
        current.Dispose();
    }

    [Fact]
    public void FutureAndRepeatedLateInputsMatchAnOnTimeIntegerWorld()
    {
        var history = new FixedStepRollback<World, (int Position, int Speed), Move, int>(8, 2,
            w => (w.Position, w.Speed), state => new World(state.Position, state.Speed), Step);
        var world = new World();
        using var reference = new World();
        for (int tick = 1; tick <= 10; ++tick)
        {
            // The two inputs for step 2 keep the order in which they reached the room.
            if (tick == 2)
            { reference.Speed = 3; }
            if (tick == 5)
            { reference.Speed = 4; }
            reference.Position += reference.Speed;
            var (move, target) = tick switch
            {
                2 => (new Move(2), (long?)40),
                6 => (new Move(3), 2L),
                8 => (new Move(4), 5L),
                _ => ((Move?)null, null)
            };
            history.Advance(ref world, tick - 1, move, target);
            if (tick >= 8)
            { Assert.Equal(reference.Position, world.Position); }
        }
        world.Dispose();
    }

    private static int Step(World world, IReadOnlyList<RollbackInput<Move>> inputs)
    {
        foreach (var input in inputs)
        { world.Speed = input.Command.Speed; }
        world.Position += world.Speed;
        return world.Position;
    }
}
