using System;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Physics;
using AiNative.Physics.Jolt;
using AiNative.PhysicsSandbox.Hosting;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
using AiNative.PhysicsSandbox.Server;
using AiNative.Server.Rooms;
using Google.Protobuf;
using Xunit;
using SandboxAction = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action;

namespace AiNative.Server.Tests.Game;

public sealed class SandboxRoomTests
{
    private sealed class Clock : TimeProvider
    {
        public long Now;
        public override long TimestampFrequency => 60;
        public override long GetTimestamp() => Interlocked.Read(ref Now);
    }

    [Fact]
    public void FullWorldFitsOnePublicSnapshotAtMaximumBodyCount()
    {
        var bodies = Enumerable.Range(0, 1024).Select(i =>
        {
            var definition = new BodyDefinition(ulong.MaxValue - 1023 + (ulong)i, ShapeKind.Box, true,
                Vector3.One, new Vector3(i, 3, 0), Quaternion.Identity);
            return new ObservedBody(definition, definition.Position, definition.Rotation, Vector3.Zero, Vector3.Zero, true);
        }).ToArray();
        var fixture = new GridRoomFixture();
        var frame = SandboxWire.EncodeWorld(bodies, ulong.MaxValue, false);
        var snapshot = new RoomFrame("Running", null, long.MaxValue, long.MaxValue,
            ByteString.Empty, frame, 0, new[] { new RoomMember(fixture.A.PlayerId, 0, true),
                new RoomMember(fixture.B.PlayerId, 1, true) }, 0, null);
        var envelope = WorkerWire.Snapshot(fixture.Route, snapshot);
        envelope.ProtocolVersion = MultiplayerCodec.Version;
        Assert.InRange(MultiplayerCodec.Encode(envelope, MessageDirection.ServerToClient).Length, 1, MultiplayerCodec.MaximumBytes);
        SandboxWire.ReadWorld(frame, out var decoded);
        Assert.Equal(bodies.Select(b => b.Id), decoded.Select(b => b.Id));
    }

    [Fact]
    public async Task RealtimeRoomStepsAtTheSelectedRateAndPublishesAtTheSelectedInterval()
    {
        var fixture = new GridRoomFixture();
        var clock = new Clock();
        var module = new PhysicsSandboxModule(new JoltWorldFactory());
        var config = JsonSerializer.Deserialize<JsonElement>("""{"bodies":[],"workerThreads":0}""");
        var createRoom = TwoPlayerRoom.RealtimeFactory(() => new SandboxRoomGame(module, config, 42),
            ticksPerSecond: 10, snapshotIntervalTicks: 2, clock);
        await using var room = createRoom(fixture.Route, () => { });
        await fixture.Start(room);
        var bytes = new Command { Generation = 1, Action = SandboxAction.SpawnBox }.ToByteString();
        var receipt = room.SubmitAsync(RoomInput.FromPayload(fixture.Relay(fixture.A, 1, 0, bytes), bytes));

        // This clock has 60 units per second. At 10 Hz the first step is due at 6 units.
        await room.SnapshotAsync(fixture.A.PlayerId);
        clock.Now = 5;
        Assert.Equal(0, (await room.CheckTimeoutsAsync()).Tick);
        Assert.False(receipt.IsCompleted);
        clock.Now = 6;
        Assert.Equal(0, (await room.CheckTimeoutsAsync()).Tick);
        Assert.Equal(1, (await receipt.WaitAsync(TimeSpan.FromSeconds(2))).Tick);
        clock.Now = 12;
        var published = await room.CheckTimeoutsAsync();
        Assert.Equal(2, published.Tick);
        SandboxWire.ReadWorld(published.Observation!, out var bodies);
        Assert.Single(bodies);
    }

    [Fact]
    public async Task LateDodgeCorrectsThePublishedHitForBothSeatsAndPreservesTheirReceipts()
    {
        var fixture = new GridRoomFixture();
        var clock = new Clock();
        var physics = new PhysicsSandboxModule(new JoltWorldFactory());
        var scene = JsonSerializer.Deserialize<JsonElement>("""
            {"workerThreads":0,"bodies":[
              {"id":"2","shape":"Sphere","dynamic":true,"size":[0.5,0.5,0.5],"position":[0,3,0],"rotation":[0,0,0,1],"mass":1,"friction":0,"restitution":0},
              {"id":"3","shape":"Box","dynamic":true,"size":[0.5,0.5,0.5],"position":[1.12,3,0],"rotation":[0,0,0,1],"mass":1,"friction":0,"restitution":0}]}
            """);
        var create = TwoPlayerRoom.RealtimeFactory(() => new SandboxRoomGame(physics, scene, 0),
            ticksPerSecond: 60, snapshotIntervalTicks: 3, clock);
        await using var room = create(fixture.Route, () => { });
        await fixture.Start(room);
        using var onTime = physics.CreatePlay(scene, 0);

        async Task AdvanceTo(int target)
        {
            // Fence queued inputs before moving the room clock.
            await room.CheckTimeoutsAsync();
            while (clock.Now < target)
            {
                long step = Interlocked.Increment(ref clock.Now);
                if (step == 2)
                { onTime.Submit(new PhysicsSandbox.ApplyImpulse(3, Vector3.UnitX)); }
                if (step == 12)
                { onTime.Submit(new PhysicsSandbox.ApplyImpulse(2, Vector3.UnitX)); }
                onTime.AdvanceTick();
                await room.CheckTimeoutsAsync();
            }
        }

        await AdvanceTo(11);
        var ball = new Command { Generation = 1, Action = SandboxAction.PushX, Target = 2 }.ToByteString();
        var first = RoomInput.FromPayload(fixture.Relay(fixture.A, 1, 9, ball), ball);
        var firstReply = room.SubmitAsync(first);
        await AdvanceTo(21);
        var accepted = await firstReply.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(12, accepted.Tick);
        Assert.True(accepted.Accepted);
        foreach (var player in new[] { fixture.A, fixture.B })
        {
            var snapshot = await room.SnapshotAsync(player.PlayerId, player.Connection);
            Assert.Equal(21, snapshot.Tick);
            var hit = SandboxWire.ReadWorld(snapshot.Observation!, out _);
            Assert.Contains(hit.Trails, trail => trail.Id == 3 && trail.SettledA == 12);
        }

        await AdvanceTo(23);
        var box = new Command { Generation = 1, Action = SandboxAction.PushX, Target = 3, PushTick = 2 }.ToByteString();
        var lateReply = room.SubmitAsync(RoomInput.FromPayload(fixture.Relay(fixture.B, 1, 0, box), box));
        await AdvanceTo(24);
        var dodge = await lateReply.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(24, dodge.Tick);
        Assert.True(dodge.Accepted);
        foreach (var player in new[] { fixture.A, fixture.B })
        {
            var snapshot = await room.SnapshotAsync(player.PlayerId, player.Connection);
            Assert.Equal(24, snapshot.Tick);
            Assert.Equal(player == fixture.A ? accepted : dodge, snapshot.LastCommandResult);
            var missed = SandboxWire.ReadWorld(snapshot.Observation!, out _);
            var target = Assert.Single(missed.Trails, trail => trail.Id == 3);
            Assert.Equal(0, target.SettledA);
            Assert.Equal(2, target.PushedB);
            Assert.Equal(24, target.SettledB);
            missed.Trails.Clear();
            missed.ClearTrailFirstTick();
            Assert.Equal(SandboxWire.EncodeWorld(onTime.CaptureObservation().State, 1, false, prediction: true), missed.ToByteString());
        }
        Assert.Equal(accepted, await room.SubmitAsync(first));
    }

    [Fact]
    public async Task ControlLossBeforeNextStepSettlesInputAndReconnectDoesNotApplyIt()
    {
        var fixture = new GridRoomFixture();
        var clock = new Clock();
        var physics = new PhysicsSandboxModule(new JoltWorldFactory());
        var scenario = JsonSerializer.Deserialize<JsonElement>("""{"bodies":[],"workerThreads":0}""");
        var createRoom = TwoPlayerRoom.RealtimeFactory(() => new SandboxRoomGame(physics, scenario, 42),
            ticksPerSecond: 60, snapshotIntervalTicks: 3, clock);
        await using var room = createRoom(fixture.Route, () => { });
        await fixture.Start(room);
        var bytes = new Command { Generation = 1, Action = SandboxAction.SpawnBox }.ToByteString();
        var request = RoomInput.FromPayload(fixture.Relay(fixture.A, 1, 0, bytes), bytes);
        var pending = room.SubmitAsync(request);
        await room.SnapshotAsync(fixture.A.PlayerId);
        Assert.False(pending.IsCompleted);
        await room.SetControlAvailableAsync(false);
        Assert.Equal("ControlUnavailable", (await pending.WaitAsync(TimeSpan.FromSeconds(2))).Code);
        clock.Now += 60;
        await room.SetControlAvailableAsync(true);
        Assert.Equal("ControlUnavailable", (await room.SubmitAsync(request)).Code);
        clock.Now += 3;
        var frame = await room.SnapshotAsync(fixture.A.PlayerId);
        Assert.Equal(3, frame.Tick);
        SandboxWire.ReadWorld(frame.Observation!, out var bodies);
        Assert.Empty(bodies);
        await room.DisconnectAsync(fixture.A.PlayerId, fixture.A.Connection);
        clock.Now += 120 * 60;
        var closed = await room.CheckTimeoutsAsync();
        Assert.Equal("ReconnectTimeout", closed.EndReason);
    }

    [Fact]
    public async Task RestartRejectsOldWorldCommandsEvenWhenBodyIdsAndTickMatch()
    {
        var f = new GridRoomFixture();
        var clock = new Clock();
        var module = new PhysicsSandboxModule(new JoltWorldFactory());
        var config = JsonSerializer.Deserialize<JsonElement>("""{"bodies":[],"workerThreads":0}""");
        var createRoom = TwoPlayerRoom.RealtimeFactory(() => new SandboxRoomGame(module, config, 42),
            ticksPerSecond: 60, snapshotIntervalTicks: 3, clock);
        await using var room = createRoom(f.Route, () => { });
        await f.Start(room);

        async Task<RoomCommandReply> Send(bool owner, SandboxAction action, long sequence)
        {
            var player = owner ? f.A : f.B;
            var bytes = new Command { Generation = 1, Action = action }.ToByteString();
            return await room.SubmitAsync(RoomInput.FromPayload(f.Relay(player, sequence, 0, bytes), bytes));
        }

        Assert.Equal("HostOnly", (await Send(false, SandboxAction.Restart, 1)).Code);
        Assert.Equal("Ok", (await Send(true, SandboxAction.Pause, 1)).Code);
        Assert.Equal("WorldPaused", (await Send(false, SandboxAction.SpawnBox, 2)).Code);
        Assert.Equal("Ok", (await Send(true, SandboxAction.Restart, 2)).Code);
        Assert.Equal("StaleWorld", (await Send(false, SandboxAction.SpawnBox, 3)).Code);
        var snapshot = await room.SnapshotAsync(f.A.PlayerId);
        var world = SandboxWire.ReadWorld(snapshot.Observation!, out var bodies);
        Assert.False(world.Paused);
        Assert.Equal(2ul, world.Generation);
        Assert.Empty(bodies);
    }
}
