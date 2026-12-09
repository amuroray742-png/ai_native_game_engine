using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using AiNative.Hosting;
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
using Xunit.Abstractions;
using Action = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action;

namespace AiNative.Server.Tests.Game;

public sealed class SandboxPredictionTests(ITestOutputHelper output)
{
    private readonly JoltWorldFactory _factory = new();

    [Fact]
    public void HorizontalClickRequiresTwoFiniteUnitComponentsOnlyForThatAction()
    {
        var push = new Command { Action = Action.PushHorizontal, Generation = 1, Target = 2, HorizontalX = -.6f, HorizontalZ = .8f };
        Assert.Equal(new Vector3(-.6f, 0, .8f), SandboxWire.PushImpulse(SandboxWire.ReadCommand(push.ToByteString())));
        foreach (float x in new[] { float.NaN, float.PositiveInfinity, 2f, 0f })
        {
            var invalid = push.Clone();
            invalid.HorizontalX = x;
            Assert.Throws<ProtocolException>(() => SandboxWire.ReadCommand(invalid.ToByteString()));
        }
        push.ClearHorizontalZ();
        Assert.Throws<ProtocolException>(() => SandboxWire.ReadCommand(push.ToByteString()));
        push.Action = Action.PushX;
        Assert.Throws<ProtocolException>(() => SandboxWire.ReadCommand(push.ToByteString()));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(62)]
    public void DelayedPlayersPushTheSameBallAndReconcileItsCollisions(int boxes)
    {
        var module = new PhysicsSandboxModule(_factory);
        var bodies = new List<BodyDefinition> {
            Body(1, ShapeKind.Box, new Vector3(80, .5f, 4), new Vector3(0, -.5f, 0), false),
            Body(2, ShapeKind.Sphere, new Vector3(.5f), new Vector3(0, .5f, 0), true)
        };
        for (int i = 0; i < boxes; ++i)
        {
            bodies.Add(Body((ulong)i + 3, ShapeKind.Box, new Vector3(.5f), new Vector3(1.001f * (i + 1), .5f, 0), true));
        }
        var config = JsonSerializer.SerializeToElement(new
        {
            workerThreads = 0,
            bodies = bodies.Select(body => new
            {
                id = body.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                shape = body.Shape.ToString(),
                dynamic = body.Dynamic,
                size = new[] { body.Size.X, body.Size.Y, body.Size.Z },
                position = new[] { body.Position.X, body.Position.Y, body.Position.Z },
                rotation = new[] { 0f, 0f, 0f, 1f },
                mass = body.Mass,
                friction = body.Friction,
                restitution = body.Restitution
            })
        });
        using var server = new SandboxRoomGame(module, config, 0);
        using var a = NewClient();
        using var b = NewClient();
        var fixture = new GridRoomFixture();
        var x = Push(Action.PushX);
        var y = Push(Action.PushY);
        var initialFrame = server.Capture();
        SandboxWire.ReadWorld(initialFrame, out var initial);
        a.Correct(0, 0, () => _factory.CreatePredictionWorld(initial));
        b.Correct(0, 0, () => _factory.CreatePredictionWorld(initial));
        var watch = Stopwatch.StartNew();
        a.Predict(1, x);
        b.Predict(1, y);
        a.AdvanceTo(8);
        b.AdvanceTo(8);
        var predictedA = a.World!.GetBodies();
        var predictedB = b.World!.GetBodies();
        double predictMs = watch.Elapsed.TotalMilliseconds;
        Assert.True(predictedA[1].Position.X > initial[1].Position.X);
        Assert.True(predictedB[1].Position.Y > initial[1].Position.Y);
        Assert.True(predictedA[2].Position.X > initial[2].Position.X);
        int movedBoxes = Enumerable.Range(2, boxes).Count(i => predictedA[i].Position.X > initial[i].Position.X + 0.00001f);
        Assert.True(movedBoxes >= Math.Min(boxes, 2));
        // Two local presentations have moved before the server receives either input.
        Assert.Equal(0, server.Tick);
        for (int i = 0; i < 3; i++)
        { server.Step(); }
        var application = new List<(int Seat, long Tick, string? Error)>();
        void Apply(int seat, long seq, Command command)
        {
            var payload = command.ToByteString();
            var sender = seat == 0 ? fixture.A : fixture.B;
            server.Submit(RoomInput.FromPayload(fixture.Relay(sender, seq, 0, payload), payload), seat,
                (error, input) => application.Add((seat, server.Tick, error)));
            server.Step();
        }
        Apply(0, 1, x);
        Apply(1, 1, y);
        Assert.Equal(new[] { (0, 4L, (string?)null), (1, 5L, (string?)null) }, application);
        while (server.Tick < 8)
        { server.Step(); }

        var frame = server.Capture();
        SandboxWire.ReadWorld(frame, out var confirmed);
        float correction = Vector3.Distance(predictedA[1].Position, confirmed[1].Position);
        Assert.True(correction > 0);
        // A receives the acknowledgement before the snapshot; B receives it after the snapshot.
        watch.Restart();
        a.Confirm(1, true, 4);
        a.Correct(8, 1, () => _factory.CreatePredictionWorld(confirmed));
        b.Correct(8, 1, () => _factory.CreatePredictionWorld(confirmed));
        b.Confirm(1, true, 5);
        Assert.False(a.HasPending);
        Assert.False(b.HasPending);
        // Continue from the same corrected step on both clients and the actual server.
        a.Predict(2, x);
        b.Predict(2, x);
        Apply(0, 2, x);
        SandboxWire.ReadWorld(server.Capture(), out var next);
        float maxPosition = 0, maxSpinError = 0, maxVelocity = 0;
        foreach (var client in new[] { a, b })
        {
            var world = client.World!.GetBodies();
            for (int i = 0; i < world.Count; ++i)
            {
                maxPosition = Math.Max(maxPosition, Vector3.Distance(world[i].Position, next[i].Position));
                maxSpinError = Math.Max(maxSpinError, 1 - Math.Abs(Quaternion.Dot(world[i].Rotation, next[i].Rotation)));
                maxVelocity = Math.Max(maxVelocity, Vector3.Distance(world[i].Velocity, next[i].Velocity));
            }
        }
        double reconcileMs = watch.Elapsed.TotalMilliseconds;
        Assert.InRange(maxPosition, 0, 0.002f);
        Assert.InRange(maxSpinError, 0, 0.0002f);
        Assert.InRange(maxVelocity, 0, 0.05f);
        int packetBytes = SnapshotBytes(fixture, frame);
        output.WriteLine($"boxes={boxes} movedBeforeConfirmation={movedBoxes} authority=4,5 correction={correction:F6} m " +
            $"sameStepPositionError={maxPosition:F6} m rotationError={maxSpinError:F6} velocityError={maxVelocity:F6} m/s " +
            $"twoClientPrediction={predictMs:F3} ms reconcileAndVerify={reconcileMs:F3} ms worldPayload={frame.Length} bytes framedSnapshot={packetBytes} bytes");
    }

    private static int SnapshotBytes(GridRoomFixture fixture, ByteString world)
    {
        var seats = new[] { new RoomMember(fixture.A.PlayerId, 0, true), new RoomMember(fixture.B.PlayerId, 1, true) };
        var snapshot = new RoomFrame("Running", null, 8, 8, ByteString.Empty, world, 0, seats, 1, null);
        var envelope = WorkerWire.Snapshot(fixture.Route, snapshot);
        envelope.ProtocolVersion = MultiplayerCodec.Version;
        int bytes = MultiplayerCodec.Encode(envelope, MessageDirection.ServerToClient).Length;
        Assert.InRange(bytes, 1, MultiplayerCodec.MaximumBytes);
        return sizeof(int) + bytes; // The TCP transport prefixes each envelope with its payload length.
    }

    [Theory]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(1024)]
    public void LargeWorldsKeepTheVisibleGeometryAndUseTheCompactSnapshot(int count)
    {
        var bodies = Enumerable.Range(0, count).Select(i =>
        {
            var definition = Body(ulong.MaxValue - (ulong)(count - 1 - i), ShapeKind.Box, Vector3.One, new Vector3(i, 1, 0), true);
            return new ObservedBody(definition, definition.Position, definition.Rotation, Vector3.UnitX, Vector3.UnitY, true);
        }).ToArray();
        var frame = SandboxWire.EncodeWorld(bodies, 1, false, prediction: true);
        var world = SandboxWire.ReadWorld(frame, out var received);
        Assert.Equal(count <= SandboxWire.PredictionBodyLimit ? count * 9 : 0, world.PredictionMotion.Count);
        Assert.Equal(bodies.Select(body => (body.Id, body.Position)), received.Select(body => (body.Id, body.Position)));
        output.WriteLine($"bodies={count} framedSnapshot={SnapshotBytes(new GridRoomFixture(), frame)} bytes");
    }

    [Fact]
    public void EveryVisibleBodyCanHaveBothPlayersAndAFullTrailInOnePublicFrame()
    {
        var bodies = Enumerable.Range(0, SandboxWire.PredictionBodyLimit).Select(i =>
        {
            var body = Body(ulong.MaxValue - 63 + (ulong)i, ShapeKind.Box, Vector3.One, new Vector3(i, 1, 0), true);
            return new ObservedBody(body, body.Position, body.Rotation, Vector3.Zero, Vector3.Zero, true);
        }).ToArray();
        var world = SandboxWire.CreateWorld(bodies, ulong.MaxValue, false, prediction: true);
        long head = long.MaxValue - 1;
        world.TrailFirstTick = head - SandboxWire.TrailSteps;
        foreach (var body in bodies)
        {
            var trail = new BodyTrail { Id = body.Id, PushedA = head - 24, PushedB = head - 23, SettledA = head, SettledB = head };
            for (int tick = 0; tick <= SandboxWire.TrailSteps; tick++)
            { trail.Poses.Add(new[] { body.Position.X, 1f, 0f, 0f, 0f, 0f, 1f }); }
            world.Trails.Add(trail);
        }
        ByteString payload = world.ToByteString();
        Assert.Equal(bodies.Length, SandboxWire.ReadWorld(payload, out _).Trails.Count);
        output.WriteLine($"maximum two-seat trajectory snapshot={SnapshotBytes(new GridRoomFixture(), payload)} bytes");
        world.Trails[0].Poses[0] = float.NaN;
        Assert.Throws<ProtocolException>(() => SandboxWire.ReadWorld(world.ToByteString(), out _));
    }

    [Fact]
    public void ExplicitPushStepPreservesSimultaneousClicksAndRespondsAtThePredictionLimit()
    {
        var body = Body(2, ShapeKind.Sphere, Vector3.One, Vector3.Zero, true);
        var baseline = new[] { new ObservedBody(body, body.Position, body.Rotation, Vector3.Zero, Vector3.Zero, true) };
        using var preview = NewClient();
        preview.Correct(0, 0, () => _factory.CreatePredictionWorld(baseline));
        preview.Predict(1, Push(Action.PushX), 25);
        Assert.Equal(24, preview.Tick);
        Assert.True(preview.World!.GetBodies()[0].Velocity.X > 0);
        preview.Predict(2, Push(Action.PushY), 24);
        using var expected = _factory.CreatePredictionWorld(baseline);
        for (int i = 1; i < 24; ++i)
        { expected.Step(1f / 60); }
        var frame = new Command { Generation = 1, TargetTick = 24, Buttons = 0 };
        SandboxInputFrame.Press(frame, Action.PushX, 2);
        SandboxInputFrame.Press(frame, Action.PushY, 2);
        SandboxWire.PredictPush(expected, frame);
        expected.Step(1f / 60);
        Assert.Equal(expected.GetBodies()[0].Position, preview.World.GetBodies()[0].Position);
        Assert.Equal(expected.GetBodies()[0].Velocity, preview.World.GetBodies()[0].Velocity);
    }

    [Fact]
    public void RejectedInputIsRemovedWhileLaterInputIsReplayedExactlyOnce()
    {
        var baseline = new[] { new ObservedBody(Body(2, ShapeKind.Sphere, Vector3.One, Vector3.Zero, true),
            Vector3.Zero, Quaternion.Identity, Vector3.Zero, Vector3.Zero, true) };
        using var p = NewClient();
        p.Correct(0, 0, () => _factory.CreatePredictionWorld(baseline));
        p.Predict(1, Push(Action.PushX));
        p.Predict(2, Push(Action.PushY));
        p.Confirm(1, false, null);
        using var expected = _factory.CreatePredictionWorld(baseline);
        expected.Step(1f / 60);
        SandboxWire.PredictPush(expected, Push(Action.PushY));
        expected.Step(1f / 60);
        Assert.Equal(expected.GetBodies()[0].Velocity, p.World!.GetBodies()[0].Velocity);
        p.Confirm(2, true, 2);
        p.Correct(2, 2, () => _factory.CreatePredictionWorld(expected.GetBodies()));
        Assert.False(p.HasPending);
        p.Reset();
        Assert.Null(p.World);
    }

    private static BodyDefinition Body(ulong id, ShapeKind shape, Vector3 size, Vector3 position, bool dynamic) =>
        new(id, shape, dynamic, size, position, Quaternion.Identity, mass: 1, friction: 0);
    private static Command Push(Action direction) => new() { Action = direction, Target = 2, Generation = 1 };
    private static RealtimePrediction<IPhysicsWorld, Command> NewClient() =>
        new(SandboxWire.PredictPush, world => world.Step(1f / 60));
}
