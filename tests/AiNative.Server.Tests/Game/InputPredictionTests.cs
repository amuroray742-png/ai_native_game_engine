using System;
using AiNative.Hosting;
using Xunit;

namespace AiNative.Server.Tests.Game;

public sealed class InputPredictionTests
{
    [Fact]
    public void HoldAndPulseCoexistAndLateReleaseChangesOnlyTheUnconfirmedSuffix()
    {
        const ulong forward = 1, push = 2;
        var keys = new ButtonInputHistory<string>(holdMask: forward);
        keys.Record(99, forward | push, "box");
        Assert.Equal(forward, keys.At(100, out var payload));
        Assert.Equal("box", payload);
        keys.Record(101, forward, "held");
        Assert.Equal(forward, keys.At(102, out _));
        keys.Record(100, 0, "release");
        Assert.Equal(0UL, keys.At(100, out _));
        Assert.Equal(forward, keys.At(101, out _));
        keys.PruneBefore(103);
        Assert.Equal(forward, keys.At(104, out _));
    }

    [Fact]
    public void TargetClockRecoversFromJitterAndFromSuspendedServer()
    {
        var clock = new InputTargetClock(60, 60);
        clock.Observe(10, 0, 0);
        Assert.Equal(12, clock.Target(0));
        clock.Observe(16, .1, .2);
        Assert.InRange(clock.Target(.6), 50, 52);
        Assert.InRange(clock.Target(30), 16, 76);
        clock.Observe(17, 30, .01);
        Assert.InRange(clock.Target(30), 18, 21);
    }

    [Fact]
    public void PacedClientEarnsAndReleasesLeadWithoutJumpingAtAnRttChange()
    {
        var clock = new InputTargetClock(60, 60);
        clock.Observe(100, 0, 0, paced: true);
        Assert.Equal(101, clock.Target(0));
        long before = clock.Target(.05);
        clock.Observe(103, .05, .7, paced: true);
        Assert.Equal(Math.Max(104, before), clock.Target(.05)); // The first unprocessed server tick.
        for (int tick = 106; tick <= 583; tick += 3)
        { clock.Observe(tick, (tick - 100) / 60d, .7, paced: true); }
        Assert.InRange(clock.Target(8.05) - 583, 43, 44);
        before = clock.Target(8.05);
        clock.Observe(583, 8.05, 0, paced: true);
        Assert.Equal(before, clock.Target(8.05));
        for (int tick = 586; tick <= 1063; tick += 3)
        { clock.Observe(tick, (tick - 100) / 60d, 0, paced: true); }
        Assert.InRange(clock.Target(16.05) - 1063, 1, 2);
    }

    [Fact]
    public void ReadingAnInputTargetDoesNotAdvanceTheClock()
    {
        var clock = new InputTargetClock(60, 60);
        clock.Observe(100, 0, 0);
        Assert.Equal(108, clock.Target(.1));
        Assert.Equal(102, clock.Target(0));
        clock.Reset();
        Assert.False(clock.HasSnapshot);
    }

    private sealed class World : IDisposable
    {
        public int Position;
        public void Dispose() { }
    }

    [Fact]
    public void RejectingOneInputReplaysOnlyTheRemainingInput()
    {
        using var prediction = new RealtimePrediction<World, int>((world, delta) => world.Position += delta, _ => { });
        prediction.Correct(0, 0, () => new World());
        prediction.Predict(1, 10);
        prediction.Predict(2, 1);
        prediction.Confirm(1, false, null);
        Assert.Equal(1, prediction.World!.Position);
        prediction.Confirm(2, true, 2);
        prediction.Correct(2, 2, () => new World { Position = 1 });
        Assert.False(prediction.HasPending);
        prediction.Reset();
        Assert.Null(prediction.World);
    }
}
