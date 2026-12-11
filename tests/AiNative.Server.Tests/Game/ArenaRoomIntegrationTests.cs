using System;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Multiplayer.Protocol.Messages;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Physics;
using AiNative.Physics.Jolt;
using AiNative.PhysicsSandbox;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
using AiNative.PhysicsSandbox.Server;
using AiNative.Server.Rooms;
using Google.Protobuf;
using Xunit;

namespace AiNative.Server.Tests.Game;

public sealed class ArenaRoomIntegrationTests
{
    private readonly GridRoomFixture _fixture = new();
    private static ArenaRoomGame Room() => new(new JoltWorldFactory(), [0, 1], 42, SandboxRoomSettings.Default);
    private static Command Frame(long target) => new() { Generation = 1, TargetTick = target, Buttons = SandboxInputFrame.JumpMask };

    private RoomInput Request(Command command, int seat, long sequence)
    {
        var bytes = command.ToByteString();
        return RoomInput.FromPayload(_fixture.Relay(seat == 0 ? _fixture.A : _fixture.B, sequence, 0, bytes), bytes, true);
    }

    private sealed class Clock : TimeProvider
    {
        public long Now;
        public override long TimestampFrequency => 60;
        public override long GetTimestamp() => Interlocked.Read(ref Now);
    }

    [Fact]
    public void PredictionUsesAuthoritativeMotionQualityForPlayersAndNeutralBodies()
    {
        using var match = ArenaSimulation.Create(new JoltWorldFactory(), [0, 1, 2, 3], 42, new ArenaRules(1, 12, 60));
        match.Step();
        var frame = SandboxWire.CreateWorld(match.Bodies, 1, false, prediction: true);
        var players = match.Players.Select(p => p.BodyId).ToHashSet();
        foreach (var player in match.Players)
        { frame.Players.Add(new ArenaSeat { Seat = player.Seat, BodyId = player.BodyId, Lives = player.Lives }); }
        SandboxWire.ReadWorld(frame.ToByteString(), out var observed);
        using var prediction = new JoltWorldFactory().CreatePredictionWorld(observed);
        Assert.Contains(observed, b => b.Dynamic && !players.Contains(b.Id));
        Assert.All(prediction.GetBodies(), b => Assert.Equal(players.Contains(b.Id) ? BodyMotion.DynamicLinearCast :
            b.Dynamic ? BodyMotion.Dynamic : BodyMotion.Static, b.Motion));
    }

    [Fact]
    public void FullWorldFitsOnePublicSnapshotAtMaximumBodyCount()
    {
        var bodies = Enumerable.Range(0, 1024).Select(i =>
        {
            var definition = new BodyDefinition(ulong.MaxValue - 1023 + (ulong)i, ShapeKind.Sphere, true,
                Vector3.One, new Vector3(i, 3, 0), Quaternion.Identity);
            return new ObservedBody(definition, definition.Position, definition.Rotation, Vector3.Zero, Vector3.Zero, true);
        }).ToArray();
        var world = SandboxWire.CreateWorld(bodies, 1, false, prediction: true);
        world.Players.Add(new ArenaSeat { Seat = 0, BodyId = bodies[0].Id, Lives = 5 });
        world.Players.Add(new ArenaSeat { Seat = 1, BodyId = bodies[1].Id, Lives = 5 });
        Assert.Empty(world.PredictionMotion);
        var frame = world.ToByteString();
        var snapshot = new RoomFrame("Running", null, long.MaxValue, long.MaxValue,
            ByteString.Empty, frame, 0, new[] { new RoomMember(_fixture.A.PlayerId, 0, true),
                new RoomMember(_fixture.B.PlayerId, 1, true) }, 0, null);
        var envelope = WorkerWire.Snapshot(_fixture.Route, snapshot);
        envelope.ProtocolVersion = MultiplayerCodec.Version;
        Assert.InRange(MultiplayerCodec.Encode(envelope, MessageDirection.ServerToClient).Length, 1, MultiplayerCodec.MaximumBytes);
        SandboxWire.ReadWorld(frame, out var decoded);
        Assert.Equal(bodies.Select(b => b.Id), decoded.Select(b => b.Id));
    }

    [Fact]
    public async Task RealtimeRoomStepsAtTheSelectedRateAndPublishesAtTheSelectedInterval()
    {
        var clock = new Clock();
        var createRoom = TwoPlayerRoom.RealtimeFactory(Room,
            ticksPerSecond: 10, snapshotIntervalTicks: 2, clock);
        await using var room = createRoom(_fixture.Route, () => { });
        await _fixture.Start(room);
        var receipt = room.SubmitAsync(Request(Frame(1), 0, 1));

        // 此时钟每秒有 60 个单位。运行频率为 10 Hz 时，第 6 个单位触发第一步。
        await room.SnapshotAsync(_fixture.A.PlayerId);
        clock.Now = 5;
        Assert.Equal(0, (await room.CheckTimeoutsAsync()).Tick);
        Assert.False(receipt.IsCompleted);
        clock.Now = 6;
        Assert.Equal(0, (await room.CheckTimeoutsAsync()).Tick);
        Assert.Equal(1, (await receipt.WaitAsync(TimeSpan.FromSeconds(2))).Tick);
        clock.Now = 12;
        var published = await room.CheckTimeoutsAsync();
        Assert.Equal(2, published.Tick);
        var world = SandboxWire.ReadWorld(published.Observation!, out _);
        Assert.Equal(301, world.Players[0].NextJumpTick);
    }

    [Fact]
    public async Task ControlLossBeforeNextStepSettlesInputAndReconnectDoesNotApplyIt()
    {
        var clock = new Clock();
        var createRoom = TwoPlayerRoom.RealtimeFactory(Room,
            ticksPerSecond: 60, snapshotIntervalTicks: 3, clock);
        await using var room = createRoom(_fixture.Route, () => { });
        await _fixture.Start(room);
        var request = Request(Frame(1), 0, 1);
        var pending = room.SubmitAsync(request);
        await room.SnapshotAsync(_fixture.A.PlayerId);
        Assert.False(pending.IsCompleted);
        await room.SetControlAvailableAsync(false);
        Assert.Equal("ControlUnavailable", (await pending.WaitAsync(TimeSpan.FromSeconds(2))).Code);
        clock.Now += 60;
        await room.SetControlAvailableAsync(true);
        Assert.Equal("ControlUnavailable", (await room.SubmitAsync(request)).Code);
        clock.Now += 3;
        var frame = await room.SnapshotAsync(_fixture.A.PlayerId);
        Assert.Equal(3, frame.Tick);
        var world = SandboxWire.ReadWorld(frame.Observation!, out _);
        Assert.All(world.Players, p => Assert.Equal(0, p.NextJumpTick));
        await room.DisconnectAsync(_fixture.A.PlayerId, _fixture.A.Connection);
        clock.Now += 120 * 60;
        var closed = await room.CheckTimeoutsAsync();
        Assert.Equal("ReconnectTimeout", closed.EndReason);
    }

    [Fact]
    public async Task RoomKeepsContiguousSnapshotWatermarkAndIndependentSeatSettlement()
    {
        var clock = new Clock();
        var factory = TwoPlayerRoom.RealtimeFactory(Room, 60, 1, clock);
        await using var room = factory(_fixture.Route, () => { });
        await _fixture.Start(room);
        var first = Request(Frame(5), 0, 1);
        var accepted = room.SubmitAsync(first);
        var retry = room.SubmitAsync(first);
        var rejected = room.SubmitAsync(Request(Frame(4), 0, 2));
        var peer = room.SubmitAsync(Request(Frame(2), 1, 1));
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
}
