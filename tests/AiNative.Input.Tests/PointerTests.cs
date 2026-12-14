using System.Collections.Generic;
using System.Numerics;
using Xunit;

namespace AiNative.Input.Tests;

public sealed class PointerTests
{
    [Fact]
    public void ExclusiveTapWaitsForDoubleAndHoldCannotClick()
    {
        var tracker = new PointerTracker();
        var seen = new List<GestureKind>();
        tracker.Gesture += sample => seen.Add(sample.Kind);
        tracker.Down(1, "map", Vector2.Zero, 0);
        tracker.Up(1, Vector2.Zero, .1);
        Assert.Empty(seen);
        tracker.Down(2, "map", Vector2.One, .2);
        tracker.Up(2, Vector2.One, .25);
        tracker.Down(1, "map", Vector2.One, 1);
        tracker.Advance(1.6);
        tracker.Up(1, Vector2.One, 2);
        tracker.Down(1, "map", Vector2.One, 3, GestureKind.Tap);
        tracker.Up(1, Vector2.One, 3.1);
        Assert.Equal(new[] { GestureKind.DoubleTap, GestureKind.LongPress, GestureKind.Tap }, seen);
    }

    [Fact]
    public void DifferentOwnersNeverCombineAndTransferCancelsFirstCapture()
    {
        var tracker = new PointerTracker();
        var seen = new List<GestureKind>();
        var pointers = new List<PointerSample>();
        tracker.Gesture += sample => seen.Add(sample.Kind);
        tracker.Pointer += pointers.Add;
        tracker.Down(1, "stick", Vector2.Zero, 0, GestureKind.None);
        tracker.Down(2, "map", Vector2.Zero, 0);
        tracker.Move(2, new Vector2(40, 0), .1);
        tracker.Up(2, new Vector2(41, 0), .2);
        Assert.Equal(new[] { GestureKind.Drag, GestureKind.Swipe }, seen);
        tracker.Transfer(1, "map", .3);
        Assert.Equal(ContactPhase.Cancel, pointers[4].Phase);
        Assert.Equal("map", tracker.Owner(1));
        tracker.CancelAll(.31);
        tracker.Advance(2);
        Assert.Equal(0, tracker.Count);
        Assert.Equal(2, seen.Count);
    }

    [Fact]
    public void ParallelPairReportsScaleRotationAndPanWithoutTap()
    {
        var tracker = new PointerTracker();
        var seen = new List<GestureSample>();
        tracker.Gesture += seen.Add;
        tracker.Down(1, "map", Vector2.Zero, 0);
        tracker.Down(2, "map", Vector2.UnitX, 0);
        tracker.Move(2, Vector2.UnitY * 2, .1);
        tracker.Up(2, Vector2.UnitY * 2, .2);
        tracker.Up(1, Vector2.Zero, .25);
        tracker.Advance(1);
        Assert.Equal(3, seen.Count);
        Assert.Equal(2, seen[0].Scale);
        Assert.Equal(1, seen[0].OtherId);
        Assert.InRange(seen[1].Radians, 1.57f, 1.58f);
        Assert.Equal(GestureKind.Pan, seen[2].Kind);
        Assert.Equal(Vector2.UnitY, seen[2].Center);
    }

    [Fact]
    public void TenPointersAndTypedFrameKeepEachEventAndClearOnNextSample()
    {
        var player = new PlayerInputState();
        var point = new PointerAction("point");
        var tap = new GestureAction("tap");
        player.Define(point, "game");
        player.Define(tap, "game");
        InputBinding a = player.Bind(point, "touch");
        InputBinding b = player.Bind(tap, "map.tap");
        var tracker = new PointerTracker();
        tracker.Pointer += value => a.Set(value, value.Time);
        tracker.Gesture += value => b.Set(value, value.Pointer.Time);
        for (int i = 0; i < 10; i++)
        {
            Assert.True(tracker.Down(i, "map", Vector2.One, 0, GestureKind.Tap));
        }
        Assert.False(tracker.Down(11, "map", Vector2.One, 0));
        tracker.Up(3, Vector2.One, .1);
        InputFrame frame = player.Sample(.1);
        Assert.Equal(12, frame.EventCount);
        Assert.Equal(9, frame.EventAt(9).Pointer?.Id);
        Assert.Equal(3, frame.Read(point)?.Id);
        Assert.Equal(GestureKind.Tap, frame.Read(tap)?.Kind);
        Assert.Null(player.Sample(.2).Read(point));
    }

    [Fact]
    public void PendingTapOverflowDropsOldestWithoutLeakingContact()
    {
        var tracker = new PointerTracker(1);
        tracker.Down(1, "map", Vector2.Zero, 0);
        tracker.Up(1, Vector2.Zero, .01);
        tracker.Down(1, "map", Vector2.One * 100, .02);
        tracker.Up(1, Vector2.One * 100, .03);
        Assert.Equal(0, tracker.Count);
        Assert.Equal(1, tracker.DroppedTaps);
        Assert.True(tracker.Down(1, "map", Vector2.Zero, .04));
    }

    [Fact]
    public void CancelDropsDelayedTapAndDoubleOnlyCannotEmitSingle()
    {
        var tracker = new PointerTracker();
        int count = 0;
        tracker.Gesture += _ => count++;
        tracker.Down(1, "map", Vector2.Zero, 0);
        tracker.Up(1, Vector2.Zero, .1);
        tracker.CancelAll(.2);
        tracker.Down(2, "map", Vector2.Zero, .3, GestureKind.DoubleTap);
        tracker.Up(2, Vector2.Zero, .4);
        tracker.Advance(1);
        Assert.Equal(0, count);
    }
}
