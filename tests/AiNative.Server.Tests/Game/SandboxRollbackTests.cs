using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using AiNative.Hosting;
using AiNative.Physics;
using AiNative.Physics.Jolt;
using AiNative.PhysicsSandbox;
using AiNative.PhysicsSandbox.Hosting;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
using AiNative.PhysicsSandbox.Server;
using AiNative.Server.Rooms;
using Google.Protobuf;
using Xunit;
using Push = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action;

namespace AiNative.Server.Tests.Game;

public sealed class SandboxRollbackTests
{
    private readonly GridRoomFixture _fixture = new();
    private readonly JsonElement _config = JsonSerializer.Deserialize<JsonElement>("""
        {"workerThreads":0,"bodies":[
          {"id":"1","shape":"Box","dynamic":false,"size":[8,0.5,4],"position":[0,-0.5,0],"rotation":[0,0,0,1],"mass":1,"friction":0,"restitution":0},
          {"id":"2","shape":"Sphere","dynamic":true,"size":[0.5,0.5,0.5],"position":[0,0.5,0],"rotation":[0,0,0,1],"mass":1,"friction":0,"restitution":0},
          {"id":"3","shape":"Box","dynamic":true,"size":[0.5,0.5,0.5],"position":[1.01,0.5,0],"rotation":[0,0,0,1],"mass":1,"friction":0,"restitution":0},
          {"id":"5","shape":"Box","dynamic":true,"size":[0.5,0.5,0.5],"position":[0,0.5,3],"rotation":[0,0,0,1],"mass":1,"friction":0,"restitution":0},
          {"id":"4","shape":"Box","dynamic":true,"size":[0.5,0.5,0.5],"position":[2.02,0.5,0],"rotation":[0,0,0,1],"mass":1,"friction":0,"restitution":0}]}
        """);
    private SandboxRoomGame Room(SandboxRoomSettings? settings = null) =>
        new(new PhysicsSandboxModule(new JoltWorldFactory()), _config, 0, settings);

    private static ByteString Physics(ByteString frame)
    {
        var world = SandboxWire.ReadWorld(frame, out _);
        world.Trails.Clear();
        world.ClearTrailFirstTick();
        return world.ToByteString();
    }

    [Fact]
    public void LatePushPublishesTheRevisedBallAndBothBoxesWithTheirRealContactTiming()
    {
        using var delayed = Room();
        using var reference = Room();
        var expected = new List<World> { World.Parser.ParseFrom(reference.Capture()) };
        for (int step = 1; step <= 24; ++step)
        {
            if (step == 1)
            { Submit(reference, Push.PushX, 1, 1, null, []); }
            if (step == 22)
            { Submit(delayed, Push.PushX, 1, 1, 1, []); }
            delayed.Step();
            reference.Step();
            expected.Add(World.Parser.ParseFrom(reference.Capture()));
        }
        var world = SandboxWire.ReadWorld(delayed.Capture(), out _);
        Assert.Equal(0, world.TrailFirstTick);
        Assert.Equal(new ulong[] { 2, 3, 4 }, world.Trails.Select(t => t.Id));
        foreach (var trail in world.Trails)
        {
            Assert.Equal(0, trail.SettledA);
            Assert.Equal(22, trail.SettledB);
            Assert.Equal(1, trail.PushedB);
            int index = world.Ids.IndexOf(trail.Id);
            for (int tick = 0; tick <= 24; ++tick)
            {
                Assert.Equal(expected[tick].Transforms.Skip(index * 10 + 3).Take(7),
                    trail.Poses.Skip(tick * 7).Take(7));
            }
        }
    }

    private void Submit(SandboxRoomGame room, Push action, int seat, long sequence, long? click,
        List<(long Head, long? Sequence, string? Error)> receipts, ulong target = 2)
    {
        var command = new Command { Action = action, Generation = 1, Target = target };
        if (action == Push.PushHorizontal)
        {
            command.HorizontalX = .6f;
            command.HorizontalZ = -.8f;
        }
        if (click.HasValue)
        { command.PushTick = click.Value; }
        var payload = command.ToByteString();
        var sender = seat == 0 ? _fixture.A : _fixture.B;
        room.Submit(RoomInput.FromPayload(_fixture.Relay(sender, sequence, room.Tick, payload), payload), seat,
            (error, input) => receipts.Add((room.Tick, input, error)));
    }

    [Theory]
    [InlineData(1, 1, 22)]    // 350 ms late
    [InlineData(1, 16, 40)]   // only the latest 24 steps can be compensated
    [InlineData(120, 40, 40)] // a future estimate cannot move an input beyond the next step
    public void LatePushReachesTheSameWorldAsAnOnTimePush(long click, long applied, long arrival)
    {
        using var reference = Room();
        using var delayed = Room();
        var receipts = new List<(long, long?, string?)>();
        for (long step = 1; step <= arrival + 8; step++)
        {
            if (step == applied)
            { Submit(reference, Push.PushX, 0, 1, null, [], 2); }
            if (step == arrival)
            { Submit(delayed, Push.PushX, 0, 1, click, receipts); }
            reference.Step();
            delayed.Step();
            if (step >= arrival)
            { Assert.Equal(Physics(reference.Capture()), Physics(delayed.Capture())); }
        }
        Assert.Equal([(arrival, (long?)1, (string?)null)], receipts);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 400)]
    [InlineData(true, 400)]
    public void LocalPreviewAndServerRewindIndependentlyControlTheSameLatePush(bool predict, int windowMs)
    {
        var settings = SandboxRoomSettings.Read(JsonSerializer.SerializeToElement(new { pushRewindMilliseconds = windowMs }));
        using var server = Room(settings);
        using var reference = Room();
        var factory = new JoltWorldFactory();
        using var preview = new RealtimePrediction<IPhysicsWorld, Command>(SandboxWire.PredictPush, world => world.Step(1f / 60));
        preview.SetEnabled(predict);
        SandboxWire.ReadWorld(server.Capture(), out var initial);
        preview.Correct(0, 0, () => factory.CreatePredictionWorld(initial));
        var command = new Command { Action = Push.PushX, Target = 2, Generation = 1, PushTick = 1 };
        preview.Predict(1, command, command.PushTick);
        preview.AdvanceTo(4);
        Assert.Equal(predict, preview.World != null);
        if (predict)
        { Assert.True(preview.World!.GetBodies().Single(body => body.Id == 2).Position.X > 0); }
        var receipts = new List<(long Head, long? Sequence, string? Error)>();
        int expected = windowMs == 0 ? 8 : 1;
        for (int tick = 1; tick <= 8; ++tick)
        {
            if (tick == expected)
            { Submit(reference, Push.PushX, 0, 1, null, []); }
            if (tick == 8)
            { Submit(server, command.Action, 0, 1, command.PushTick, receipts); }
            reference.Step();
            server.Step();
        }
        var snapshot = server.Capture();
        var authoritative = SandboxWire.ReadWorld(snapshot, out var bodies);
        Assert.Equal(expected, authoritative.Trails.Single(trail => trail.Id == 2).PushedA);
        Assert.Equal(Physics(reference.Capture()), Physics(snapshot));
        Assert.Equal([(8L, (long?)1, (string?)null)], receipts);
        preview.Correct(8, 1, () => factory.CreatePredictionWorld(bodies));
        Assert.False(preview.HasPending);
        Assert.Null(preview.World);
    }

    [Theory]
    [InlineData(0, 80)]
    [InlineData(16, 80)]
    [InlineData(17, 79)]
    [InlineData(199, 69)]
    [InlineData(400, 56)]
    [InlineData(1000, 20)]
    public void ConfiguredMillisecondsLimitTheActualRewindAndPublishedPushStamp(int milliseconds, int applied)
    {
        var settings = SandboxRoomSettings.Read(JsonSerializer.SerializeToElement(new { pushRewindMilliseconds = milliseconds }));
        using var delayed = Room(settings);
        using var reference = Room();
        for (int step = 1; step <= 80; ++step)
        {
            if (step == applied)
            { Submit(reference, Push.PushX, 0, 1, null, []); }
            if (step == 80)
            { Submit(delayed, Push.PushX, 0, 1, 1, []); }
            reference.Step();
            delayed.Step();
        }
        var frame = delayed.Capture();
        Assert.Equal(Physics(reference.Capture()), Physics(frame));
        var world = SandboxWire.ReadWorld(frame, out _);
        var trail = Assert.Single(world.Trails, item => item.Id == 2);
        Assert.Equal(applied, trail.PushedA);
        Assert.Equal(80, trail.SettledA);
        Assert.Equal(80 - SandboxWire.TrailSteps, world.TrailFirstTick);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("1001")]
    [InlineData("1.5")]
    [InlineData("\"200\"")]
    public void InvalidRoomWindowIsRejectedAtConfigurationLoad(string value)
    {
        using var json = JsonDocument.Parse("{\"pushRewindMilliseconds\":" + value + "}");
        Assert.Throws<ProtocolException>(() => SandboxRoomSettings.Read(json.RootElement));
    }

    [Fact]
    public void HorizontalClickUsesTheRecordedDirectionWhenRewound()
    {
        using var reference = Room();
        using var delayed = Room();
        for (int step = 1; step <= 30; step++)
        {
            if (step == 3)
            { Submit(reference, Push.PushHorizontal, 0, 1, null, [], 5); }
            if (step == 24)
            { Submit(delayed, Push.PushHorizontal, 0, 1, 3, [], 5); }
            reference.Step();
            delayed.Step();
        }
        Assert.Equal(Physics(reference.Capture()), Physics(delayed.Capture()));
        SandboxWire.ReadWorld(delayed.Capture(), out var bodies);
        var box = bodies.Single(body => body.Id == 5);
        Assert.True(box.Position.X > .1f && box.Position.Z < 2.9f);
    }

    [Fact]
    public void EarlierClickArrivingLastReplaysBothPlayersWithoutDuplicatingReceipts()
    {
        using var reference = Room();
        using var delayed = Room();
        var receipts = new List<(long, long?, string?)>();
        for (int step = 1; step <= 39; step++)
        {
            if (step == 8)
            { Submit(reference, Push.PushX, 0, 1, null, []); }
            if (step == 11)
            { Submit(reference, Push.PushY, 1, 1, null, []); }
            if (step == 21)
            { Submit(delayed, Push.PushY, 1, 1, 11, receipts); }
            if (step == 29)
            { Submit(delayed, Push.PushX, 0, 1, 8, receipts); }
            reference.Step();
            delayed.Step();
            if (step >= 29)
            { Assert.Equal(Physics(reference.Capture()), Physics(delayed.Capture())); }
        }
        Assert.Equal([(21L, (long?)1, (string?)null), (29L, (long?)2, (string?)null)], receipts);
    }

    [Fact]
    public void SameStepPushesAndFurtherBackfillsReuseTheRevisedCheckpoints()
    {
        using var reference = new PhysicsSandboxModule(new JoltWorldFactory()).CreatePlay(_config, 0);
        using var delayed = Room();
        var receipts = new List<(long, long?, string?)>();
        for (int step = 1; step <= 48; step++)
        {
            if (step == 9)
            {
                reference.Submit(new ApplyImpulse(2, Vector3.UnitX));
                reference.Submit(new ApplyImpulse(2, Vector3.UnitY));
            }
            if (step == 18)
            { reference.Submit(new ApplyImpulse(3, Vector3.UnitX)); }
            if (step == 23)
            { Submit(delayed, Push.PushX, 0, 1, 9, receipts); }
            if (step == 27)
            { Submit(delayed, Push.PushY, 1, 1, 9, receipts); }
            if (step == 36)
            { Submit(delayed, Push.PushX, 0, 2, 18, receipts, 3); }
            reference.AdvanceTick();
            delayed.Step();
            if (step >= 36)
            {
                var world = SandboxWire.EncodeWorld(reference.CaptureObservation().State, 1, false, prediction: true);
                Assert.Equal(world, Physics(delayed.Capture()));
            }
        }
        Assert.Equal([(23L, (long?)1, (string?)null), (27L, (long?)2, (string?)null),
            (36L, (long?)3, (string?)null)], receipts);
    }

    [Fact]
    public void OldPushCannotCrossRemovalOrControlLoss()
    {
        using var reference = Room();
        using var delayed = Room();
        var receipts = new List<(long, long?, string?)>();
        for (int step = 1; step <= 32; step++)
        {
            if (step == 3)
            {
                Submit(reference, Push.Remove, 0, 1, null, [], 3);
                Submit(delayed, Push.Remove, 0, 1, null, receipts, 3);
            }
            if (step == 4)
            { Submit(reference, Push.PushX, 1, 1, null, []); }
            if (step == 11)
            { Submit(delayed, Push.PushX, 1, 1, 1, receipts); }
            if (step == 14)
            { Submit(delayed, Push.PushX, 1, 2, 1, receipts, 3); }
            if (step == 16)
            {
                reference.CancelPending("RoomNotRunning");
                delayed.CancelPending("RoomNotRunning");
                Submit(reference, Push.PushY, 0, 2, null, []);
            }
            if (step == 25)
            { Submit(delayed, Push.PushY, 0, 2, 1, receipts); }
            reference.Step();
            delayed.Step();
            if (step >= 25)
            { Assert.Equal(Physics(reference.Capture()), Physics(delayed.Capture())); }
        }
        Assert.Equal((14L, (long?)3, "UnknownBody"), receipts[2]);
    }
}
