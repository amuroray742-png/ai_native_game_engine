using System;
using System.Text.Json;
using AiNative.Hosting;
using AiNative.Physics.Jolt;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
using AiNative.PhysicsSandbox.Server;
using AiNative.Server.Rooms;
using Google.Protobuf;
using Xunit;

namespace AiNative.Server.Tests.Game;

public sealed class ArenaRoomGameTests
{
    private readonly GridRoomFixture _fixture = new();
    private long _sequence;

    private static ArenaRoomGame Room(int windowMs = 400, int cap = 60, int[]? seats = null) =>
        new(new JoltWorldFactory(), seats ?? [0, 1, 2, 3], 42, SandboxRoomSettings.Read(JsonSerializer.SerializeToElement(new
        {
            pushRewindMilliseconds = windowMs,
            drops = new { intervalSeconds = 5, maxPerBatch = 12, maxOnField = cap }
        })));

    private static Command Stick(long tick, int x, int z) => new()
    {
        Generation = 1,
        TargetTick = tick,
        Buttons = x == 0 && z == 0 ? 0 : SandboxInputFrame.MoveMask,
        StickX = x,
        StickZ = z
    };

    private void Send(ArenaRoomGame room, int seat, long tick, int x, int z, Action<string?, long?>? reply = null)
    {
        var bytes = Stick(tick, x, z).ToByteString();
        var relay = _fixture.Relay(_fixture.A, ++_sequence, room.Tick, bytes);
        room.Submit(RoomInput.FromPayload(relay, bytes, true), seat, reply ?? ((error, _) => Assert.Null(error)));
    }

    private static World Frame(ArenaRoomGame room) => SandboxWire.ReadWorld(room.Capture(), out _);

    [Fact]
    public void DelayedTurnAcrossRandomDropMatchesOnTimeWorldAndUnchangedSampleSkipsReplay()
    {
        using var early = Room();
        using var late = Room();
        for (int tick = 1; tick <= 320; tick++)
        {
            if (tick == 280)
            {
                Send(early, 3, 285, 50, 60);
                Send(late, 3, 285, 50, 60);
            }
            if (tick == 297)
            { Send(early, 3, 299, -70, 40); }
            if (tick == 302)
            {
                Send(late, 3, 295, 50, 60);
                Assert.True(Frame(late).Ids.Count > 17);
            }
            if (tick == 307)
            {
                Assert.Equal(0, late.ReplayedSteps);
                Send(late, 3, 299, -70, 40);
            }
            early.Step();
            late.Step();
        }
        Assert.True(late.ReplayedSteps >= 8);
        Assert.Equal(early.Capture(), late.Capture());
        Assert.Equal(4, Frame(late).Players.Count);
    }

    [Fact]
    public void LateTurnCanUndoAnAlreadyPublishedFall()
    {
        using var early = Room(1000, 0);
        using var late = Room(1000, 0);
        Send(early, 0, 1, 0, 22);
        Send(late, 0, 1, 0, 22);
        for (int tick = 1; tick <= 221; tick++)
        {
            if (tick == 116)
            { Send(early, 0, 116, 0, -100); }
            if (tick == 162)
            {
                Assert.Equal(4, Frame(late).Players[0].Lives);
                Send(late, 0, 116, 0, -100);
            }
            early.Step();
            late.Step();
        }
        Assert.Equal(5, Frame(late).Players[0].Lives);
        Assert.Equal(early.Capture(), late.Capture());
    }

    [Fact]
    public void LastLifeRestoredByLateTurnKeepsTheMatchRunning()
    {
        using var early = Room(1000, 0, [0, 1]);
        using var late = Room(1000, 0, [0, 1]);
        Send(early, 0, 1, 0, 22);
        Send(late, 0, 1, 0, 22);
        for (int tick = 1; tick <= 866; tick++)
        {
            if (tick == 756)
            { Send(early, 0, 756, 0, -100); }
            if (tick == 801)
            {
                Assert.Equal(0, Frame(late).Players[0].Lives);
                Assert.False(Frame(late).HasWinnerSeat);
                Send(late, 0, 756, 0, -100);
            }
            early.Step();
            late.Step();
        }
        Assert.Equal(1, Frame(late).Players[0].Lives);
        Assert.Null(late.FinishReason);
        Assert.Equal(early.Capture(), late.Capture());
    }

    [Fact]
    public void DisconnectStopsOnlyThatSeatAndCancelsItsFutureInput()
    {
        using var room = Room();
        Send(room, 1, 1, 100, 0);
        Send(room, 2, 1, 0, 100);
        string? cancelled = null;
        Send(room, 1, 9, -100, 0, (error, _) => cancelled = error);
        room.Step();
        room.DisconnectSeat(1);
        for (int i = 0; i < 10; i++)
        { room.Step(); }
        Assert.Equal("RoomNotRunning", cancelled);
        Assert.Equal(0, Frame(room).Players[1].StickX);
        Assert.Equal(100, Frame(room).Players[2].StickZ);
        Send(room, 1, 12, 10, 0);
        room.Step();
        Assert.Equal(10, Frame(room).Players[1].StickX);
    }

    [Theory]
    [InlineData(false, "GameWon", 2)]
    [InlineData(true, "GameDraw", -1)]
    public void ResultIsPublishedOnlyWhenTheDecidingStepLeavesTheWindow(bool draw, string reason, int winner)
    {
        using var room = Room();
        foreach (var player in Frame(room).Players)
        { if (draw || player.Seat != 2) { room.ForfeitSeat(player.Seat); } }
        for (int i = 0; i < 24; i++)
        { room.Step(); }
        Assert.False(Frame(room).HasWinnerSeat);
        Assert.Null(room.FinishReason);
        room.Step();
        Assert.Equal(reason, room.FinishReason);
        Assert.Equal(winner, Frame(room).WinnerSeat);
        Assert.True(Frame(room).HasWinnerSeat);
    }

    [Theory]
    [InlineData(101, 0)]
    [InlineData(100, 1)]
    [InlineData(int.MinValue, 0)]
    public void WireRejectsStickOutsideUnitDisk(int x, int z) =>
        Assert.Throws<ProtocolException>(() => SandboxWire.ReadCommand(Stick(1, x, z).ToByteString()));
}
