using System;
using System.Numerics;
using Xunit;

namespace AiNative.Input.Tests;

public sealed class PermissionTests
{
    private static readonly ButtonAction Jump = new("jump");
    private static readonly VectorAction Move = new("move");

    [Fact]
    public void DisconnectAfterAnotherSourceTakesOverDoesNotPressTwice()
    {
        using var player = new PlayerInputState();
        player.Define(Jump, "play");
        InputBinding key = player.Bind(Jump, "key");
        InputBinding pad = player.Bind(Jump, "pad");
        key.Set(true, 1);
        player.Sample(1);
        Assert.True(player.Buffer.TryConsume(Jump));
        pad.Set(true, 2);
        key.Cancel("Disconnected");
        InputFrame frame = player.Sample(3);
        Assert.Equal("pad", frame.EventAt(0).BindingId);
        Assert.Equal(InputChange.Canceled, frame.EventAt(1).Change);
        Assert.True(frame.IsHeld(Jump));
        Assert.False(frame.WasPressed(Jump));
        Assert.False(player.Buffer.TryConsume(Jump));
    }

    [Fact]
    public void ClosingModalDoesNotReinterpretOriginalPress()
    {
        using var player = new PlayerInputState();
        player.Define(Jump, "play");
        InputBinding key = player.Bind(Jump, "key");
        using (player.SetContext("dialog", "play", 5, false))
        {
            Assert.False(key.Set(true, 1));
        }
        Assert.False(key.Set(true, 1));
        InputFrame blocked = player.Sample(1);
        Assert.Equal("dialog", blocked.EventAt(0).Reason);
        Assert.Equal("AwaitNeutral", blocked.EventAt(1).Reason);
        Assert.False(blocked.WasPressed(Jump));
        key.Set(false, 1);
        key.Set(true, 1);
        Assert.True(player.Sample(1).WasPressed(Jump));
    }

    [Fact]
    public void NestedRulesAreScopedAndInterruptAlsoRemovesUnconsumedPress()
    {
        using var player = new PlayerInputState();
        player.Define(Jump, "play");
        player.Define(Move, "play", resume: ResumeMode.OnNextValue);
        InputBinding jump = player.Bind(Jump, "key");
        InputBinding move = player.Bind(Move, "stick");
        jump.Set(true, 0);
        move.Set(Vector2.One, 0);
        player.Sample(0);
        using var block = player.SetContext("menu", "play", 5, false);
        using var allow = player.SetContext("camera", "play", 6, true, Move);
        Assert.Equal("menu", player.Blocker(Jump));
        Assert.Null(player.Blocker(Move));
        Assert.False(player.Buffer.TryConsume(Jump));
        move.Set(Vector2.UnitY, 1);
        Assert.Equal(Vector2.UnitY, player.Sample(1).Read(Move));
        allow.Dispose();
        Assert.False(move.Set(Vector2.One, 2));
        Assert.Equal(Vector2.Zero, player.Sample(2).Read(Move));
        block.Dispose();
        Assert.True(move.Set(Vector2.One, 3));
        Assert.Equal(Vector2.One, player.Sample(3).Read(Move));
    }

    [Fact]
    public void FocusLossCancelsQueuedAndPublishedInputUntilReleased()
    {
        using var player = new PlayerInputState();
        player.Define(Jump, "play");
        InputBinding key = player.Bind(Jump, "key");
        key.Set(true, 1);
        player.Interrupt("FocusLost");
        Assert.Equal("FocusLost", player.Sample(1).EventAt(0).Reason);
        key.Set(false, 2);
        key.Set(true, 2);
        Assert.True(player.Sample(2).IsHeld(Jump));
        player.Interrupt("Pause");
        Assert.False(key.Set(true, 3));
        Assert.False(player.Sample(3).IsHeld(Jump));
        Assert.False(player.Buffer.TryConsume(Jump));
    }

    [Theory]
    [InlineData(InputSource.Assistant)]
    [InlineData(InputSource.Replay)]
    [InlineData(InputSource.Test)]
    public void ActionTakeoverDoesNotOwnHumanJumpOrPreventReclaim(InputSource source)
    {
        using var player = new PlayerInputState();
        player.Define(Jump, "play");
        player.Define(Move, "play");
        InputBinding jump = player.Bind(Jump, "keyboard");
        InputBinding stick = player.Bind(Move, "stick");
        InputBinding remote = player.Bind(Move, "remote", source);
        player.SetControl(source, ControlMode.Exclusive, Move);
        Assert.Equal(source, player.Owner(Move));
        Assert.False(stick.Set(Vector2.UnitX, 0));
        Assert.True(remote.Set(Vector2.UnitY, 0));
        Assert.True(jump.Set(true, 0));
        InputFrame frame = player.Sample(0);
        Assert.True(frame.WasPressed(Jump));
        Assert.Equal(Vector2.UnitY, frame.Read(Move));
        player.Reclaim();
        Assert.Equal(Vector2.Zero, player.Sample(1).Read(Move));
        Assert.False(remote.Set(Vector2.UnitY, 2));
        stick.Set(Vector2.Zero, 2);
        Assert.True(stick.Set(Vector2.UnitX, 2));
    }

    [Fact]
    public void ObserverCannotInjectAndAssistedControlMergesBothSources()
    {
        using var player = new PlayerInputState();
        player.Define(Jump, "play");
        Assert.Throws<ArgumentException>(() => player.Bind(Jump, "x", InputSource.Observer));
        InputBinding a = player.Bind(Jump, "key");
        InputBinding b = player.Bind(Jump, "bot", InputSource.Assistant);
        player.SetControl(InputSource.Assistant, ControlMode.Assist);
        Assert.True(a.Set(true, 0));
        Assert.True(b.Set(true, 1));
        Assert.Equal(1, player.Sample(1).Read(Jump).Presses);
        player.Reclaim();
        Assert.True(player.Sample(1).IsHeld(Jump));
    }

    [Fact]
    public void DeniedAgentCannotStarveHumanSampling()
    {
        using var player = new PlayerInputState(capacity: 1);
        player.Define(Jump, "play");
        InputBinding key = player.Bind(Jump, "key");
        InputBinding bot = player.Bind(Jump, "bot", InputSource.Assistant);
        for (int i = 0; i < 1000; i++)
        { Assert.False(bot.Set(true, 0)); }
        Assert.True(key.Set(true, 0));
        InputFrame frame = player.Sample(0);
        Assert.Equal(999, frame.OmittedDenials);
        Assert.Equal(0, frame.LostEvents);
        Assert.True(frame.WasPressed(Jump));
    }

    [Fact]
    public void DeltaOverflowDoesNotClearAnotherSource()
    {
        using var player = new PlayerInputState(capacity: 1);
        var look = new AxisAction("look");
        player.Define(look, "play", MergeMode.Delta);
        InputBinding a = player.Bind(look, "a");
        InputBinding b = player.Bind(look, "b");
        Assert.True(a.Set(1f, 0));
        Assert.False(b.Set(2f, 0));
        InputFrame frame = player.Sample(0);
        Assert.Equal(1f, frame.Read(look));
        Assert.Equal(1f, player.Buffer.ConsumeDelta(look));
        Assert.Equal(1, frame.LostEvents);
    }

    [Fact]
    public void LostReleaseCancelsOnlyAffectedBindingAndCanResync()
    {
        using var player = new PlayerInputState(capacity: 1);
        player.Define(Jump, "play");
        player.Define(Move, "play");
        InputBinding key = player.Bind(Jump, "key");
        InputBinding stick = player.Bind(Move, "pad");
        stick.Set(Vector2.One, 0);
        player.Sample(0);
        key.Set(true, 1);
        Assert.False(stick.Set(Vector2.Zero, 1));
        InputFrame frame = player.Sample(1);
        Assert.Equal(1, frame.LostEvents);
        Assert.Equal(InputChange.Overflow, frame.EventAt(1).Change);
        Assert.True(frame.WasPressed(Jump));
        Assert.Equal(Vector2.Zero, frame.Read(Move));
        stick.Set(Vector2.Zero, 2);
        player.Sample(2);
        stick.Set(Vector2.UnitY, 3);
        Assert.Equal(Vector2.UnitY, player.Sample(3).Read(Move));
    }
}
