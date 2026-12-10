using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Hosting;
using AiNative.Physics.Jolt;
using AiNative.PhysicsSandbox.Hosting;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
using AiNative.PhysicsSandbox.Server;
using AiNative.Server.Rooms;
using Google.Protobuf;
using Xunit;
using Xunit.Abstractions;
using Button = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action;

namespace AiNative.Server.Tests.Game;

public sealed class SandboxInputFrameTests(ITestOutputHelper output)
{
    private readonly GridRoomFixture _fixture = new();
    private static readonly JsonElement Config = JsonSerializer.Deserialize<JsonElement>("""
        {"workerThreads":0,"bodies":[
        {"id":"2","shape":"Box","dynamic":true,"size":[0.5,0.5,0.5],"position":[0,3,0],"rotation":[0,0,0,1],"mass":1,"friction":0,"restitution":0}]}
        """);

    private static SandboxRoomGame Room() => new(new PhysicsSandboxModule(new JoltWorldFactory()), Config, 0);

    private static Command Frame(long target, params Button[] keys)
    {
        var command = new Command { Generation = 1, Buttons = 0, TargetTick = target };
        foreach (var key in keys)
        { SandboxInputFrame.Press(command, key, SandboxWire.IsPush(key) || key == Button.Remove ? 2UL : 0); }
        return command;
    }

    private RoomInput Request(Command command, int seat, long sequence)
    {
        var bytes = command.ToByteString();
        return RoomInput.FromPayload(_fixture.Relay(seat == 0 ? _fixture.A : _fixture.B, sequence, 0, bytes), bytes, command.HasButtons);
    }

    [Fact]
    public void EarlyFramesFromBothSeatsExecuteTogetherAndReleasedLateFrameCostsNoReplay()
    {
        using var room = Room();
        var replies = new List<(long Tick, long? Seq, string? Error)>();
        void Reply(string? error, long? sequence) => replies.Add((room.Tick, sequence, error));
        room.Submit(Request(Frame(6, Button.PushX), 0, 1), 0, Reply);
        room.Submit(Request(Frame(7, Button.PushY), 0, 2), 0, Reply);
        room.Submit(Request(Frame(3, Button.PushY), 1, 1), 1, Reply);
        room.Submit(Request(Frame(6, Button.PushX, Button.PushY), 1, 2), 1, Reply);
        while (room.Tick < 8)
        { room.Step(); }
        Assert.Equal([(3L, (long?)3, (string?)null), (6L, 1, null), (6L, 4, null), (7L, 2, null)], replies);
        Assert.Equal(0, room.ReplayedSteps);
        room.Submit(Request(Frame(8), 0, 3), 0, Reply);
        room.Step();
        Assert.Equal(0, room.ReplayedSteps);
        SandboxWire.ReadWorld(room.Capture(), out var bodies);
        Assert.InRange(bodies[0].Velocity.X, 1.98f, 2f);
        Assert.True(bodies[0].Velocity.Y > 1f);
    }

    private sealed class Clock : TimeProvider
    {
        public long Now;
        public override long TimestampFrequency => 60;
        public override long GetTimestamp() => Interlocked.Read(ref Now);
    }

    [Fact]
    public async Task RoomKeepsContiguousSnapshotWatermarkAndIndependentSeatSettlement()
    {
        var clock = new Clock();
        var factory = TwoPlayerRoom.RealtimeFactory(Room, 60, 1, clock);
        await using var room = factory(_fixture.Route, () => { });
        await _fixture.Start(room);
        var first = Request(Frame(5, Button.PushX), 0, 1);
        var accepted = room.SubmitAsync(first);
        var retry = room.SubmitAsync(first);
        var rejected = room.SubmitAsync(Request(Frame(4, Button.PushY), 0, 2));
        var peer = room.SubmitAsync(Request(Frame(2, Button.PushY), 1, 1));
        await room.CheckTimeoutsAsync();
        clock.Now = 2;
        await room.CheckTimeoutsAsync();
        Assert.True((await peer.WaitAsync(TimeSpan.FromSeconds(2))).Accepted);
        Assert.False(accepted.IsCompleted);
        Assert.False(rejected.IsCompleted);
        Assert.Equal(0, (await room.SnapshotAsync(_fixture.A.PlayerId)).LastRequestSequence);
        clock.Now = 5;
        await room.CheckTimeoutsAsync();
        Assert.Equal(await accepted.WaitAsync(TimeSpan.FromSeconds(2)), await retry.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("InvalidInputTick", (await rejected).Code);
        Assert.Equal(5, (await rejected).Tick);
        var snapshot = await room.SnapshotAsync(_fixture.A.PlayerId);
        Assert.Equal(2, snapshot.LastRequestSequence);
        Assert.Equal(5, snapshot.LastCommandResult!.Tick);
    }

    [Fact]
    public void AFrameReportsAppliedIfOneKeyMovesTheBox()
    {
        using var room = Room();
        var command = Frame(1, Button.PushX, Button.PushY);
        command.Targets[0].Body = 999;
        string? result = "pending";
        room.Submit(Request(command, 0, 1), 0, (error, _) => result = error);
        room.Step();
        Assert.Null(result);
        SandboxWire.ReadWorld(room.Capture(), out var bodies);
        Assert.Equal(0f, bodies[0].Velocity.X);
        Assert.True(bodies[0].Velocity.Y > 0f);
    }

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
    public void RoomReplaysReleasedHoldAndDoesNotRepeatPulseOnMissingFrames()
    {
        using var early = new SandboxRoomGame(new PhysicsSandboxModule(new JoltWorldFactory()), Config, 0,
            heldPushButtons: SandboxInputFrame.Bit(Button.PushX));
        using var late = new SandboxRoomGame(new PhysicsSandboxModule(new JoltWorldFactory()), Config, 0,
            heldPushButtons: SandboxInputFrame.Bit(Button.PushX));
        void Send(SandboxRoomGame room, long seq, long target, params Button[] keys) =>
            room.Submit(Request(Frame(target, keys), 0, seq), 0, (error, _) => Assert.Null(error));
        foreach (var room in new[] { early, late })
        { Send(room, 1, 1, Button.PushX, Button.PushY); }
        Send(early, 2, 3, Button.PushX);
        Send(early, 3, 5);
        for (int tick = 1; tick <= 9; tick++)
        {
            if (tick == 6)
            { Send(late, 2, 3, Button.PushX); }
            if (tick == 8)
            { Send(late, 3, 5); }
            early.Step();
            late.Step();
            if (tick == 6)
            { Assert.Equal(0, late.ReplayedSteps); }
        }
        Assert.True(late.ReplayedSteps > 0);
        var a = SandboxWire.ReadWorld(early.Capture(), out var bodies);
        var b = SandboxWire.ReadWorld(late.Capture(), out _);
        Assert.Equal(a.Transforms, b.Transforms);
        Assert.Equal(a.PredictionMotion, b.PredictionMotion);
        Assert.InRange(bodies[0].Velocity.X, 3.9f, 4f);
        Assert.InRange(bodies[0].Velocity.Y, -1f, 1f);
    }

    [Fact]
    public void RefreshedReleaseEndsTheHeldImpulseAndDoesNotApplyTheClickTwice()
    {
        ulong heldKey = SandboxInputFrame.Bit(Button.PushX), pulse = SandboxInputFrame.Bit(Button.PushY);
        SandboxRoomGame HeldRoom() => new(new PhysicsSandboxModule(new JoltWorldFactory()), Config, 0, heldPushButtons: heldKey);
        using var room = HeldRoom();
        using var reference = HeldRoom();
        var sender = new ButtonInputSender();
        long sequence = 0;
        for (long tick = 1; tick <= 30; tick++)
        {
            ulong held = tick < 3 ? heldKey : 0;
            ulong clicked = tick == 1 ? pulse : 0;
            if (sender.TrySample(tick, sequence + 1, held, clicked, out ulong buttons) && tick != 3)
            {
                long sent = ++sequence;
                var command = Frame(tick);
                if ((buttons & heldKey) != 0)
                { SandboxInputFrame.Press(command, Button.PushX, 2); }
                if ((buttons & pulse) != 0)
                { SandboxInputFrame.Press(command, Button.PushY, 2); }
                room.Submit(Request(command, 0, sent), 0, (error, _) =>
                {
                    Assert.Null(error);
                    sender.Confirm(sent, true);
                });
            }
            // The first release at 3 was never written. The refresh at 9 first tells physics to stop applying X.
            if (tick == 1 || tick == 9)
            {
                var command = tick == 1 ? Frame(1, Button.PushX, Button.PushY) : Frame(9);
                reference.Submit(Request(command, 0, tick == 1 ? 1 : 2), 0, (error, _) => Assert.Null(error));
            }
            room.Step();
            reference.Step();
        }
        Assert.Equal(2, sequence);
        Assert.Equal(0, room.ReplayedSteps);
        var expected = SandboxWire.ReadWorld(reference.Capture(), out _);
        var actual = SandboxWire.ReadWorld(room.Capture(), out _);
        Assert.Equal(expected.Transforms, actual.Transforms);
        Assert.Equal(expected.PredictionMotion, actual.PredictionMotion);
    }

    [Fact]
    public void MatchedHeldFrameReturnsThePredictedRuleErrorWithoutReplay()
    {
        using var room = new SandboxRoomGame(new PhysicsSandboxModule(new JoltWorldFactory()), Config, 0,
            heldPushButtons: SandboxInputFrame.Bit(Button.PushX));
        var replies = new List<string?>();
        void Send(long target)
        {
            var frame = Frame(target, Button.PushX);
            frame.Targets[0].Body = 999;
            room.Submit(Request(frame, 0, target), 0, (error, _) => replies.Add(error));
        }
        Send(1);
        room.Step();
        room.Step();
        Send(2);
        room.Step();
        Send(4);
        room.Step();
        Assert.Equal(["UnknownBody", "UnknownBody", "UnknownBody"], replies);
        Assert.Equal(0, room.ReplayedSteps);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CollapsedLateFramesKeepIndividualHeldOutcomes(bool initiallyHeld)
    {
        using var room = new SandboxRoomGame(new PhysicsSandboxModule(new JoltWorldFactory()), Config, 0,
            SandboxRoomSettings.Read(JsonSerializer.SerializeToElement(new { pushRewindMilliseconds = 0 })), SandboxInputFrame.Bit(Button.PushX));
        var replies = new List<string?>();
        void Send(long tick, Button key, ulong target)
        {
            var frame = Frame(tick, key);
            frame.Targets[0].Body = target;
            room.Submit(Request(frame, 0, tick), 0, (error, _) => replies.Add(error));
        }
        if (initiallyHeld)
        { Send(1, Button.PushX, 999); }
        while (room.Tick < 4)
        { room.Step(); }
        replies.Clear();
        Send(2, Button.PushX, 999);
        Send(3, Button.PushX, 999);
        Send(4, Button.PushY, 2);
        room.Step();
        Assert.Equal(["UnknownBody", "UnknownBody", null], replies);
        Assert.Equal(0, room.ReplayedSteps);
    }

    [Fact]
    public void MixedBoundaryFrameStartsHoldingOnItsActualStepDuringPeerReplay()
    {
        SandboxRoomGame HeldRoom() => new(new PhysicsSandboxModule(new JoltWorldFactory()), Config, 0,
            heldPushButtons: SandboxInputFrame.Bit(Button.PushX));
        using var expected = HeldRoom();
        using var late = HeldRoom();
        void Send(SandboxRoomGame room, int seat, long target, params Button[] keys) =>
            room.Submit(Request(Frame(target, keys), seat, 1), seat, (error, _) => Assert.Null(error));
        Send(expected, 1, 6, Button.PushY);
        while (late.Tick < 10)
        { late.Step(); expected.Step(); }
        Send(expected, 0, 11, Button.SpawnBox, Button.PushX);
        Send(late, 0, 5, Button.SpawnBox, Button.PushX);
        Send(late, 1, 6, Button.PushY);
        late.Step();
        expected.Step();
        late.Step();
        expected.Step();
        Assert.True(late.ReplayedSteps > 0);
        var a = SandboxWire.ReadWorld(expected.Capture(), out _);
        var b = SandboxWire.ReadWorld(late.Capture(), out _);
        Assert.Equal(a.Transforms, b.Transforms);
        Assert.Equal(a.PredictionMotion, b.PredictionMotion);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompareClickToAuthorityAndPhysicalReplay(bool jitter)
    {
        using var legacy = Room();
        using var scheduled = Room();
        var inputClock = new InputTargetClock(60, SandboxInputFrame.MaximumLead);
        int[] clicks = [24, 43, 62, 81, 100, 119, 138, 157];
        int[] up = jitter ? [3, 3, 8, 3, 4, 8, 3, 3] : Enumerable.Repeat(3, clicks.Length).ToArray();
        var targets = new long[clicks.Length];
        var start = new double[clicks.Length];
        var elapsed = new Stopwatch();
        var times = new List<double>[] { [], [] };
        var steps = new List<long>[] { [], [] };
        elapsed.Start();
        for (int tick = 1; tick <= clicks[^1] + 12; tick++)
        {
            // The click is sampled just after the numbered step. Packets enter the room before a due step.
            double deadline = tick * 1000d / 60;
            while (elapsed.Elapsed.TotalMilliseconds < deadline)
            { Thread.Sleep(1); }
            for (int i = 0; i < clicks.Length; i++)
            {
                if (tick != clicks[i] + up[i])
                { continue; }
                var original = new Command { Generation = 1, Action = Button.PushX, Target = 2, PushTick = clicks[i] };
                int clickIndex = i;
                legacy.Submit(Request(original, 0, i + 1), 0, (error, _) => Record(0, legacy, clickIndex, error));
                scheduled.Submit(Request(Frame(targets[i], Button.PushX), 0, i + 1), 0, (error, _) => Record(1, scheduled, clickIndex, error));
            }
            legacy.Step();
            scheduled.Step();
            if (tick % 3 == 0 && tick >= 3)
            { inputClock.Observe(tick - 2, tick / 60d, 5 / 60d); }
            int click = Array.IndexOf(clicks, tick);
            if (click >= 0)
            {
                start[click] = elapsed.Elapsed.TotalMilliseconds;
                targets[click] = inputClock.Target(tick / 60d);
            }
        }

        void Record(int mode, SandboxRoomGame room, int click, string? error)
        {
            Assert.Null(error);
            steps[mode].Add(room.Tick - clicks[click]);
            times[mode].Add(elapsed.Elapsed.TotalMilliseconds - start[click]);
        }
        for (int mode = 0; mode < 2; mode++)
        {
            Assert.Equal(clicks.Length, steps[mode].Count);
            output.WriteLine("jitter={0} mode={1} replayed={2} clickToSettlementSteps=[{3}] meanMs={4:F2} maxMs={5:F2}",
                jitter, mode == 0 ? "legacy" : "scheduled", mode == 0 ? legacy.ReplayedSteps : scheduled.ReplayedSteps,
                string.Join(",", steps[mode]), times[mode].Average(), times[mode].Max());
        }
        Assert.Equal(up.Select(delay => (long)delay), steps[0]);
        Assert.Equal(up.Select(delay => (long)Math.Max(5, delay)), steps[1]);
        Assert.True(scheduled.ReplayedSteps < legacy.ReplayedSteps);
        if (!jitter)
        { Assert.Equal(0, scheduled.ReplayedSteps); }
        else
        { Assert.True(scheduled.ReplayedSteps > 0); }
    }
}
