using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Hosting;
using AiNative.Physics.Jolt;
using AiNative.PhysicsSandbox;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
using AiNative.PhysicsSandbox.Server;
using AiNative.Server.Lifecycle;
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

    private void Send(ArenaRoomGame room, int seat, long tick, int x, int z, Action<string?, long?>? reply = null, bool jump = false)
    {
        var frame = Stick(tick, x, z);
        if (jump)
        { frame.Buttons |= SandboxInputFrame.JumpMask; }
        var bytes = frame.ToByteString();
        var relay = _fixture.Relay(_fixture.A, ++_sequence, room.Tick, bytes);
        room.Submit(RoomInput.FromPayload(relay, bytes, true), seat, reply ?? ((error, _) => Assert.Null(error)));
    }

    private static World Frame(ArenaRoomGame room) => SandboxWire.ReadWorld(room.Capture(), out _);

    [Fact]
    public async Task LateInputDoesNotPublishIntermediateWorldsOrDuplicateDiagnosticTicks()
    {
        var output = new StringWriter();
        var id = Guid.NewGuid();
        await using (var trace = new ArenaTraceWriter(output))
        using (var room = new ArenaRoomGame(new JoltWorldFactory(), [0, 1], 42, SandboxRoomSettings.Default, (trace, id)))
        {
            room.Step();
            room.Step();
            Send(room, 0, 1, 60, 0);
            room.Step();
            Assert.True(room.ReplayedSteps > 0);
        }
        string[] lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("room,tick,seat,x,y,z,replayed,contactStartedWithSeats", lines[0]);
        Assert.Equal(7, lines.Length);
        var rows = lines.Skip(1).Select(line => line.Split(',')).ToArray();
        Assert.All(rows, row => Assert.Equal(id.ToString(), row[0]));
        Assert.Equal(new[] { "1", "2", "3" }, rows.Where(row => row[2] == "0").Select(row => row[1]));
        Assert.Equal(new[] { "1", "2", "3" }, rows.Where(row => row[2] == "1").Select(row => row[1]));
        Assert.All(rows, row => Assert.Equal("2", row[6]));
    }

    [Fact]
    public async Task ReplayingFromAnOlderCheckpointDoesNotPublishConfirmedPrefixTwice()
    {
        var output = new StringWriter();
        await using (var trace = new ArenaTraceWriter(output))
        using (var room = new ArenaRoomGame(new JoltWorldFactory(), [0, 1], 42, SandboxRoomSettings.Default,
            (trace, Guid.NewGuid())))
        {
            for (int i = 0; i < 25; i++)
            {
                room.Step();
            }
            Send(room, 0, 2, 60, 0);
            room.Step();
            Assert.Equal(25, room.ReplayedSteps);
        }
        var rows = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Skip(1).Select(line => line.Split(',')).Where(row => row[2] == "0").ToArray();
        Assert.Equal(Enumerable.Range(1, 26).Select(tick => tick.ToString()), rows.Select(row => row[1]));
        Assert.Equal("0", rows[0][6]);
        Assert.Equal("25", rows[1][6]);
    }

    [Fact]
    public async Task SlowDiagnosticWriterDoesNotBlockRoomProgress()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var trace = new ArenaTraceWriter(new TestWriter(() =>
        {
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10));
        }));
        Task stepping = Task.Run(() =>
        {
            using var room = new ArenaRoomGame(new JoltWorldFactory(), [0, 1], 42,
                new SandboxRoomSettings(new ArenaRules(), milliseconds: 0), (trace, Guid.NewGuid()));
            room.Step();
            room.Step();
            Assert.Equal(2, room.Tick);
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await stepping.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            release.Set();
            await stepping;
        }
    }

    [Fact]
    public async Task BlockedEvidenceDrainUsesRoleDeadlineAndReportsUncleanShutdown()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var trace = new ArenaTraceWriter(new TestWriter(() =>
        {
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10));
        }));
        var lifetime = new RoleLifetime();
        lifetime.Register("worker-evidence", _ => trace.DisposeAsync().AsTask());
        try
        {
            using (var room = new ArenaRoomGame(new JoltWorldFactory(), [0, 1], 42, SandboxRoomSettings.Default,
                (trace, Guid.NewGuid())))
            {
                room.Step();
            }
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var result = await lifetime.StopAsync(TimeSpan.FromMilliseconds(100)).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(result.Clean);
            Assert.True(Assert.Single(result.Failures).TimedOut);
            Assert.Equal(RoleState.Faulted, lifetime.State);
        }
        finally
        {
            release.Set();
            await trace.DisposeAsync();
        }
    }

    [Fact]
    public async Task DiagnosticWriteFailureCannotChangeSettlement()
    {
        var trace = new ArenaTraceWriter(new TestWriter(() => throw new IOException("diagnostic disk full")));
        var error = await Assert.ThrowsAsync<IOException>(async () =>
        {
            await using (trace)
            using (var room = new ArenaRoomGame(new JoltWorldFactory(), [0, 1], 42,
                new SandboxRoomSettings(new ArenaRules(), milliseconds: 0), (trace, Guid.NewGuid())))
            {
                long? completed = null;
                Send(room, 0, 1, 60, 0, (rejection, sequence) =>
                {
                    Assert.Null(rejection);
                    completed = sequence;
                });
                room.Step();
                Assert.Equal(1, completed);
                Assert.Equal(1, room.Tick);
                room.Step();
                Assert.Equal(2, room.Tick);
            }
        });
        Assert.Equal("diagnostic disk full", error.Message);
    }

    private sealed class TestWriter(System.Action write) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            if (value?.StartsWith("room,", StringComparison.Ordinal) != true)
            {
                write();
            }
            base.WriteLine(value);
        }
    }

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

    [Theory]
    [InlineData(4)]
    [InlineData(0)]
    public void LateTurnRestoresPublishedLifeAndMatchContinues(int livesAfterFall)
    {
        using var early = Room(1000, 0, [0, 1]);
        using var late = Room(1000, 0, [0, 1]);
        Send(early, 0, 1, 0, 22);
        Send(late, 0, 1, 0, 22);
        while (late.Tick < 1500 && Frame(late).Players[0].Lives > livesAfterFall)
        { late.Step(); }
        Assert.Equal(livesAfterFall, Frame(late).Players[0].Lives);
        Assert.False(Frame(late).HasWinnerSeat);
        long turn = late.Tick - 45;
        while (early.Tick < turn - 1)
        { early.Step(); }
        Send(early, 0, turn, 0, -100);
        Send(late, 0, turn, 0, -100);
        long end = late.Tick + 66;
        while (early.Tick < end)
        { early.Step(); }
        while (late.Tick < end)
        { late.Step(); }
        Assert.Equal(livesAfterFall + 1, Frame(late).Players[0].Lives);
        Assert.Null(late.FinishReason);
        Assert.Equal(early.Capture(), late.Capture());
    }

    [Fact]
    public void DelayedJumpWithHeldStickReplaysOnceAndCooldownExpiresOnStep300()
    {
        using var early = Room(cap: 0);
        using var late = Room(cap: 0);
        for (int tick = 1; tick <= 320; tick++)
        {
            if (tick == 16)
            { Send(early, 0, 16, 10, 0, jump: true); }
            if (tick == 23)
            { Send(late, 0, 16, 10, 0, jump: true); }
            if (tick is 24 or 315 or 316)
            {
                Send(early, 0, tick, 10, 0, jump: true);
                Send(late, 0, tick, 10, 0, jump: true);
            }
            early.Step();
            late.Step();
            if (tick < 23)
            { continue; }
            Assert.Equal(early.Capture(), late.Capture());
            var world = SandboxWire.ReadWorld(late.Capture(), out var bodies);
            var player = world.Players[0];
            Assert.Equal(tick < 316 ? 316 : 616, player.NextJumpTick);
            Assert.Equal(0, world.Players[1].NextJumpTick);
            if (tick is 23 or 316)
            { Assert.True(bodies.Single(b => b.Id == player.BodyId).Velocity.Y > 1); }
        }
        Assert.True(late.ReplayedSteps > 0);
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

    [Fact]
    public void LostReleaseIsRefreshedWithoutRepeatingJump()
    {
        using var room = Room();
        using var expected = Room();
        var sender = new ButtonInputSender();
        long sent = 0;
        for (long tick = 1; tick <= 30; tick++)
        {
            ulong held = tick < 3 ? SandboxInputFrame.MoveMask : 0;
            ulong pressed = tick == 1 ? SandboxInputFrame.JumpMask : 0;
            if (sender.TrySample(tick, sent + 1, held, pressed, out ulong buttons) && tick != 3)
            {
                long sequence = ++sent;
                Send(room, 0, tick, held != 0 ? 50 : 0, 0, (error, _) =>
                {
                    Assert.Null(error);
                    sender.Confirm(sequence, true);
                }, jump: (buttons & SandboxInputFrame.JumpMask) != 0);
            }
            if (tick == 1 || tick == 9)
            { Send(expected, 0, tick, tick == 1 ? 50 : 0, 0, jump: tick == 1); }
            room.Step();
            expected.Step();
            Assert.Equal(expected.Capture(), room.Capture());
        }
        Assert.Equal(2, sent);
        Assert.Equal(0, room.ReplayedSteps);
        var player = Frame(room).Players[0];
        Assert.Equal(0, player.StickX);
        Assert.Equal(301, player.NextJumpTick);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("1001")]
    [InlineData("1.5")]
    [InlineData("\"200\"")]
    public void InvalidRewindWindowIsRejectedAtConfigurationLoad(string value)
    {
        using var json = JsonDocument.Parse("{\"pushRewindMilliseconds\":" + value + "}");
        Assert.Throws<ProtocolException>(() => SandboxRoomSettings.Read(json.RootElement));
    }

    [Fact]
    public void WireAcceptsOnlyStartOrACompleteArenaInputSample()
    {
        var start = new Command { Generation = 1, Action = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action.StartMatch };
        Assert.Equal(start, SandboxWire.ReadCommand(start.ToByteString()));
        start.TargetTick = 1;
        Assert.Throws<ProtocolException>(() => SandboxWire.ReadCommand(start.ToByteString()));
        var frame = Stick(1, 0, 0);
        frame.Buttons = 1UL << 3;
        Assert.Throws<ProtocolException>(() => SandboxWire.ReadCommand(frame.ToByteString()));
    }

    [Theory]
    [InlineData(101, 0)]
    [InlineData(100, 1)]
    [InlineData(int.MinValue, 0)]
    public void WireRejectsStickOutsideUnitDisk(int x, int z) =>
        Assert.Throws<ProtocolException>(() => SandboxWire.ReadCommand(Stick(1, x, z).ToByteString()));
}
