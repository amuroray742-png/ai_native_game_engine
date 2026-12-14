using System;
using System.Numerics;
using Xunit;

namespace AiNative.Input.Tests;

// 避免并发测试的运行时初始化干扰当前线程的分配测量。
[CollectionDefinition("Input allocation", DisableParallelization = true)]
public sealed class InputAllocationCollection { }

[Collection("Input allocation")]
public sealed class SamplingTests
{
    private static readonly ButtonAction Jump = new("jump");
    private static readonly VectorAction Move = new("move");
    private static readonly AxisAction Look = new("look");

    [Fact]
    public void TwoTapsBetweenStepsPreserveEdgesAndOrderedCauses()
    {
        using var player = new PlayerInputState();
        player.Define(Jump, "play");
        InputBinding key = player.Bind(Jump, "space");
        key.Set(true, 1);
        key.Set(false, 1);
        key.Set(true, 1);
        key.Set(false, 1.1);
        InputFrame frame = player.Sample(1.2);
        Assert.Equal(4, frame.EventCount);
        Assert.Equal(2, frame.Read(Jump).Presses);
        Assert.Equal(2, frame.Read(Jump).Releases);
        Assert.False(frame.Read(Jump).Held);
        Assert.True(frame.WasPressed(Jump));
        Assert.True(frame.WasPressed(Jump));
        InputFrame copy = frame.Capture();
        Assert.False(player.Sample(2).WasPressed(Jump));
        Assert.Throws<InvalidOperationException>(() => frame.Read(Jump));
        Assert.True(player.Buffer.TryConsume(Jump, out Press first));
        Assert.Equal(copy.EventAt(0).Sequence, first.Sequence);
        Assert.True(player.Buffer.TryConsume(Jump, out Press second));
        Assert.Equal(copy.EventAt(2).Sequence, second.Sequence);
        Assert.False(player.Buffer.TryConsume(Jump));
        Assert.Equal("space", second.BindingId);
        Assert.Equal(InputChange.Released, copy.EventAt(3).Change);
        Assert.Throws<ArgumentOutOfRangeException>(() => copy.EventAt(4));
    }

    [Fact]
    public void CatchUpCarriesDirectionButConsumesDeltaAndJumpOnce()
    {
        using var player = new PlayerInputState();
        player.Define(Jump, "play");
        player.Define(Move, "play");
        player.Define(Look, "play", MergeMode.Delta);
        InputBinding key = player.Bind(Jump, "jump");
        InputBinding stick = player.Bind(Move, "stick");
        InputBinding mouse = player.Bind(Look, "mouse");
        stick.Set(Vector2.UnitY, 0);
        key.Set(true, 0);
        mouse.Set(3f, 0);
        player.Sample(0);
        mouse.Set(-1f, 1);
        InputFrame frame = player.Sample(1);
        Assert.Equal(-1, frame.Read(Look));
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(Vector2.UnitY, frame.Read(Move));
            Assert.Equal(i == 0, player.Buffer.TryConsume(Jump));
            Assert.Equal(i == 0 ? 2f : 0f, player.Buffer.ConsumeDelta(Look));
            player.Buffer.EndStep();
        }
        Assert.Equal(0, player.Sample(1).Read(Look));
    }

    [Fact]
    public void ButtonMergesOverlappingSourcesAndCancelDoesNotCreateClick()
    {
        using var player = new PlayerInputState();
        player.Define(Jump, "play");
        InputBinding a = player.Bind(Jump, "first");
        InputBinding b = player.Bind(Jump, "second");
        a.Set(true, 0);
        b.Set(true, 1);
        a.Set(false, 2);
        InputFrame frame = player.Sample(2);
        Assert.True(frame.IsHeld(Jump));
        Assert.Equal(1, frame.Read(Jump).Presses);
        Assert.Equal(0, frame.Read(Jump).Releases);
        Assert.Equal(InputChange.Unchanged, frame.EventAt(1).Change);
        b.Cancel("Disconnect");
        InputFrame next = player.Sample(3);
        Assert.Equal(1, next.Read(Jump).Cancellations);
        Assert.Equal(0, next.Read(Jump).Releases);
        Assert.Equal("Disconnect", next.EventAt(0).Reason);
        Assert.True(player.Buffer.TryConsume(Jump));
    }

    [Theory]
    [InlineData(MergeMode.Strongest, 1f)]
    [InlineData(MergeMode.Priority, -0.1f)]
    public void MergeUsesRegistrationOrderForTies(MergeMode mode, float result)
    {
        using var player = new PlayerInputState();
        player.Define(Move, "play", mode);
        InputBinding a = player.Bind(Move, "a");
        InputBinding b = player.Bind(Move, "b");
        InputBinding c = player.Bind(Move, "c", priority: 1);
        b.Set(-Vector2.UnitX, 0);
        a.Set(Vector2.UnitX, 0);
        c.Set(new Vector2(-0.1f, 0), 0);
        Assert.Equal(result, player.Sample(0).Read(Move).X);
        c.Set(new Vector2(0.2f, 0), 0);
        c.Set(Vector2.Zero, 0);
        Assert.Equal(1f, player.Sample(0).Read(Move).X);
    }

    [Theory]
    [InlineData(FullBuffer.KeepLatest, 3, PressResult.ReplacedOldest)]
    [InlineData(FullBuffer.KeepOldest, 1, PressResult.DroppedNewest)]
    public void FullPressBufferHasExplicitPolicy(FullBuffer policy, int sequence, PressResult expected)
    {
        using var player = new PlayerInputState();
        player.Define(Jump, "play", presses: new PressPolicy(capacity: 1, whenFull: policy));
        InputBinding key = player.Bind(Jump, "key");
        key.Set(true, 0);
        key.Set(false, 0);
        key.Set(true, 0);
        Assert.Equal(expected, player.Sample(0).EventAt(2).BufferResult);
        Assert.True(player.Buffer.TryConsume(Jump, out Press press));
        Assert.Equal(sequence, press.Sequence);
    }

    [Fact]
    public void ExpirationUsesSelectedClockAndExclusiveEnd()
    {
        using var player = new PlayerInputState();
        var second = new ButtonAction("timed");
        var third = new ButtonAction("stepped");
        player.Define(Jump, "play");
        player.Define(second, "play", presses: new PressPolicy(BufferMode.Seconds, 0.5));
        player.Define(third, "play", presses: new PressPolicy(BufferMode.Steps, 2));
        InputBinding a = player.Bind(Jump, "a");
        InputBinding b = player.Bind(second, "b");
        InputBinding c = player.Bind(third, "c");
        a.Set(true, 1);
        b.Set(true, 1);
        c.Set(true, 1);
        player.Sample(1.49);
        Assert.Equal(1, player.Buffer.Pending(second));
        player.Sample(1.5);
        Assert.Equal(1, player.Buffer.Expired(second));
        Assert.False(player.Buffer.TryConsume(second));
        player.Buffer.EndStep();
        Assert.False(player.Buffer.TryConsume(Jump));
        Assert.Equal(1, player.Buffer.Pending(third));
        Assert.Throws<ArgumentOutOfRangeException>(() => player.Buffer.EndSteps(0));
        player.Buffer.EndSteps(10);
        Assert.False(player.Buffer.TryConsume(third));
    }

    [Fact]
    public void ClockAndValuesRejectInvalidDataWithoutChangingState()
    {
        using var player = new PlayerInputState();
        player.Define(Move, "play");
        InputBinding stick = player.Bind(Move, "stick");
        stick.Set(Vector2.UnitY, 2);
        Assert.Throws<ArgumentOutOfRangeException>(() => player.Sample(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => stick.Set(new Vector2(float.NaN), 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => player.Sample(double.PositiveInfinity));
        Assert.Equal(Vector2.UnitY, player.Sample(2).Read(Move));
        Assert.Throws<InvalidOperationException>(() => player.Define(Jump, "play"));
    }

    [Fact]
    public void SnapshotRemainsIndependentAcrossDisposalAndOtherPlayers()
    {
        using var one = new PlayerInputState();
        using var two = new PlayerInputState();
        one.Define(Jump, "play");
        two.Define(Jump, "play");
        InputBinding key = one.Bind(Jump, "key");
        key.Set(true, 0);
        InputFrame frame = one.Sample(0);
        InputFrame saved = frame.Capture();
        Assert.False(two.Sample(0).IsHeld(Jump));
        one.Dispose();
        Assert.Throws<InvalidOperationException>(() => frame.IsHeld(Jump));
        Assert.Throws<ObjectDisposedException>(() => key.Set(false, 1));
        Assert.True(saved.IsHeld(Jump));
    }

    [Fact]
    public void PollingReportsEdgesInOrderAndWaitsForNeutralAfterBlocking()
    {
        using var player = new PlayerInputState();
        player.Define(Move, "play");
        InputBinding stick = player.Bind(Move, "stick");
        stick.Poll(Vector2.UnitX, 0);
        stick.Poll(Vector2.Zero, 0);
        Assert.Equal(2, player.Sample(0).EventCount);
        stick.Poll(Vector2.Zero, 1);
        Assert.Equal(0, player.Sample(1).EventCount);
        stick.Poll(Vector2.UnitX, 2);
        player.Sample(2);
        using (player.SetContext("menu", "play", 1, false))
        { player.Sample(2); }
        Assert.False(stick.Poll(Vector2.UnitX, 3));
        stick.Poll(Vector2.Zero, 3);
        Assert.True(stick.Poll(Vector2.UnitX, 3));
        Assert.Equal(Vector2.UnitX, player.Sample(3).Read(Move));
        Assert.Throws<ArgumentOutOfRangeException>(() => stick.Poll(Vector2.UnitX, 2));
    }

    [Fact]
    public void WarmSamplingAndQueriesAllocateNoManagedMemory()
    {
        using var player = new PlayerInputState();
        player.Define(Jump, "play");
        InputBinding key = player.Bind(Jump, "key");
        int hits = 0;
        void Run()
        {
            for (int i = 0; i < 4096; i++)
            {
                key.Set(true, 0);
                key.Set(false, 0);
                InputFrame frame = player.Sample(0);
                if (frame.WasPressed(Jump) && player.Buffer.TryConsume(Jump))
                { hits++; }
                player.Buffer.EndStep();
            }
        }
        Run();
        // 先结束其他夹具大数组触发的回收，再在同一线程测量完整的 4096 次循环。
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long before = GC.GetAllocatedBytesForCurrentThread();
        Run();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        GC.KeepAlive(new byte[1024]);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before - bytes >= 1024);
        Assert.Equal(8192, hits);
        Assert.Equal(0, bytes);
    }
}
