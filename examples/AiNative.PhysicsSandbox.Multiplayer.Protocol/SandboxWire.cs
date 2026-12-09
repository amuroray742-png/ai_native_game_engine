using System;
using System.Collections.Generic;
using System.Numerics;
using AiNative.Hosting;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Physics;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
using Google.Protobuf;
using SandboxAction = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action;

namespace AiNative.PhysicsSandbox.Multiplayer.Protocol
{
    public static class SandboxWire
    {
        // Bound work on the Unity main thread as well as the public frame size.
        public const int PredictionBodyLimit = 64;
        public const int ArenaPredictionBodyLimit = 128;
        // Client prediction lead and published pose budget are independent of the room's rewind window.
        public const int PushHistorySteps = 24;
        public const int TrailSteps = 28;
        public const int MaximumPushRewindSteps = 60;
        public const float ObserverSpeed = 1.2f;

        public static Command ReadCommand(ByteString data)
        {
            if (!WireValidation.TryValidate(data.Span, Command.Descriptor, 2))
            { throw new ProtocolException("InvalidMessage", "Invalid sandbox command."); }
            var command = Command.Parser.ParseFrom(data);
            if (command.HasButtons)
            {
                SandboxInputFrame.Validate(command);
                return command;
            }
            if (command.HasTargetTick || command.Targets.Count != 0 || command.StickX != 0 || command.StickZ != 0)
            { throw new ProtocolException("InvalidMessage", "Input frame is missing its button states."); }
            ValidateAction(command);
            return command;
        }

        internal static void ValidateAction(Command command)
        {
            bool push = IsPush(command.Action);
            bool horizontal = command.Action == SandboxAction.PushHorizontal;
            bool needsTarget = command.Action == SandboxAction.Remove || push;
            if (!command.HasGeneration || command.Generation == 0 || command.Action <= SandboxAction.None ||
                command.Action > SandboxAction.StartMatch || command.Action == SandboxAction.Move ||
                command.HasTarget != needsTarget || (needsTarget && command.Target == 0) ||
                command.HasHorizontalX != horizontal || command.HasHorizontalZ != horizontal ||
                (horizontal && !(Math.Abs(PushImpulse(command).LengthSquared() - 1f) <= 0.00001f)) ||
                (command.HasPushTick && (command.PushTick < 1 || !push)))
            { throw new ProtocolException("InvalidMessage", "Invalid sandbox command fields."); }
        }

        public static bool IsPush(SandboxAction action) =>
            action == SandboxAction.PushX || action == SandboxAction.PushY || action == SandboxAction.PushHorizontal;

        public static Vector3 PushImpulse(Command command) => command.Action == SandboxAction.PushHorizontal
            ? new Vector3(command.HorizontalX, 0, command.HorizontalZ) : PushImpulse(command.Action);

        public static Vector3 PushImpulse(SandboxAction action) => action switch
        {
            SandboxAction.PushX => Vector3.UnitX,
            SandboxAction.PushY => Vector3.UnitY,
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };

        public static void PredictPush(IPhysicsWorld world, Command command)
        {
            foreach (var action in SandboxInputFrame.Actions(command))
            {
                if (IsPush(action.Action))
                { PredictButton(world, action); }
            }
        }

        private static void PredictButton(IPhysicsWorld world, Command command)
        {
            foreach (var body in world.GetBodies())
            {
                if (body.Id != command.Target || !body.Dynamic)
                { continue; }
                world.ApplyImpulse(body.Id, PushImpulse(command));
                return;
            }
        }

        public static ByteString EncodeWorld(IReadOnlyList<ObservedBody> bodies, ulong generation, bool paused, bool prediction = false) =>
            CreateWorld(bodies, generation, paused, prediction).ToByteString();

        public static World CreateWorld(IReadOnlyList<ObservedBody> bodies, ulong generation, bool paused, bool prediction,
            bool arena = false)
        {
            var world = new World { Generation = generation, Paused = paused };
            bool includeMotion = prediction && bodies.Count <= (arena ? ArenaPredictionBodyLimit : PredictionBodyLimit);
            foreach (var body in bodies)
            {
                world.Ids.Add(body.Id);
                world.Flags.Add((body.Shape == ShapeKind.Box ? 1u : 0u) | (body.Dynamic ? 2u : 0u) |
                    (includeMotion && body.Active ? 4u : 0u));
                Write(world, body.Size);
                Write(world, body.Position);
                world.Transforms.Add(body.Rotation.X);
                world.Transforms.Add(body.Rotation.Y);
                world.Transforms.Add(body.Rotation.Z);
                world.Transforms.Add(body.Rotation.W);
                if (includeMotion)
                {
                    var motion = world.PredictionMotion;
                    motion.Add(body.Velocity.X);
                    motion.Add(body.Velocity.Y);
                    motion.Add(body.Velocity.Z);
                    motion.Add(body.AngularVelocity.X);
                    motion.Add(body.AngularVelocity.Y);
                    motion.Add(body.AngularVelocity.Z);
                    motion.Add(body.Mass);
                    motion.Add(body.Friction);
                    motion.Add(body.Restitution);
                }
            }
            return world;
        }

        private static void Write(World world, Vector3 value)
        {
            world.Transforms.Add(value.X);
            world.Transforms.Add(value.Y);
            world.Transforms.Add(value.Z);
        }

        public static World ReadWorld(ByteString data, out IReadOnlyList<ObservedBody> bodies)
        {
            if (!WireValidation.TryValidate(data.Span, World.Descriptor, 2))
            { throw new ProtocolException("InvalidMessage", "Invalid sandbox world."); }
            var world = World.Parser.ParseFrom(data);
            if (!world.HasPaused || world.Generation == 0 || world.Ids.Count > 1024 ||
                world.Flags.Count != world.Ids.Count || world.Transforms.Count != world.Ids.Count * 10)
            { throw new ProtocolException("InvalidMessage", "Invalid sandbox world fields."); }
            bool predictive = world.PredictionMotion.Count != 0;
            int limit = world.Players.Count > 0 ? ArenaPredictionBodyLimit : PredictionBodyLimit;
            if (predictive && (world.Ids.Count > limit || world.PredictionMotion.Count != world.Ids.Count * 9))
            { throw new ProtocolException("InvalidMessage", "Invalid prediction motion count."); }
            var result = new ObservedBody[world.Ids.Count];
            var values = world.Transforms;
            for (int i = 0; i < result.Length; ++i)
            {
                if (world.Ids[i] == 0 || (i > 0 && world.Ids[i - 1] >= world.Ids[i]) || world.Flags[i] > (predictive ? 7u : 3u))
                { throw new ProtocolException("InvalidMessage", "Invalid sandbox body."); }
                int j = i * 10;
                var size = new Vector3(values[j], values[j + 1], values[j + 2]);
                var position = new Vector3(values[j + 3], values[j + 4], values[j + 5]);
                var rotation = new Quaternion(values[j + 6], values[j + 7], values[j + 8], values[j + 9]);
                try
                {
                    var motion = world.PredictionMotion;
                    int m = i * 9;
                    var velocity = predictive ? new Vector3(motion[m], motion[m + 1], motion[m + 2]) : Vector3.Zero;
                    var spin = predictive ? new Vector3(motion[m + 3], motion[m + 4], motion[m + 5]) : Vector3.Zero;
                    if (!BodyDefinition.Finite(velocity) || !BodyDefinition.Finite(spin))
                    { throw new ProtocolException("InvalidMessage", "Non-finite prediction velocity."); }
                    var definition = new BodyDefinition(world.Ids[i], (world.Flags[i] & 1) == 0 ? ShapeKind.Sphere : ShapeKind.Box,
                        (world.Flags[i] & 2) != 0, size, position, rotation,
                        predictive ? motion[m + 6] : 1, predictive ? motion[m + 7] : 0.5f, predictive ? motion[m + 8] : 0);
                    result[i] = new ObservedBody(definition, position, rotation, velocity, spin, (world.Flags[i] & 4) != 0);
                }
                catch (ArgumentException error) { throw new ProtocolException("InvalidMessage", error.Message); }
            }
            ValidateArena(world, result);
            ValidateTrails(world, result);
            bodies = result;
            return world;
        }

        private static void ValidateArena(World world, ObservedBody[] bodies)
        {
            if (world.Players.Count == 0 && !world.HasWinnerSeat)
            { return; }
            if (world.Players.Count < 2 || world.Players.Count > 4 || world.HasTrailFirstTick || world.Trails.Count != 0)
            { throw new ProtocolException("InvalidMessage", "Invalid arena roster."); }
            int previous = -1, survivors = 0, survivor = -1;
            foreach (var player in world.Players)
            {
                if (player.Seat <= previous || player.Seat > 3 || player.Lives < 0 || player.Lives > 5 || player.NextJumpTick < 0 ||
                    (player.Lives > 0) != (player.BodyId != 0) || !SandboxInputFrame.ValidStick(player.StickX, player.StickZ))
                { throw new ProtocolException("InvalidMessage", "Invalid arena player."); }
                previous = player.Seat;
                if (player.Lives == 0)
                { continue; }
                var body = Array.Find(bodies, item => item.Id == player.BodyId);
                if (body == null || !body.Dynamic || body.Shape != ShapeKind.Sphere)
                { throw new ProtocolException("InvalidMessage", "Missing player ball."); }
                foreach (var peer in world.Players)
                {
                    if (peer.Seat < player.Seat && peer.BodyId == player.BodyId)
                    { throw new ProtocolException("InvalidMessage", "Duplicate player ball."); }
                }
                survivors++;
                survivor = player.Seat;
            }
            if (world.HasWinnerSeat && (survivors > 1 || world.WinnerSeat != survivor))
            { throw new ProtocolException("InvalidMessage", "Invalid arena result."); }
        }

        private static void ValidateTrails(World world, IReadOnlyList<ObservedBody> bodies)
        {
            if (world.Trails.Count == 0 && !world.HasTrailFirstTick)
            { return; }
            if (!world.HasTrailFirstTick || world.TrailFirstTick < 0 || world.Trails.Count == 0 ||
                world.PredictionMotion.Count == 0 || world.Trails.Count > bodies.Count)
            { throw new ProtocolException("InvalidMessage", "Invalid physics trail header."); }
            int bodyIndex = 0;
            int count = world.Trails[0].Poses.Count;
            if (count < 7 || count > (TrailSteps + 1) * 7 || count % 7 != 0 ||
                world.TrailFirstTick > long.MaxValue - count / 7)
            { throw new ProtocolException("InvalidMessage", "Invalid physics trail length."); }
            long lastTick = world.TrailFirstTick + count / 7 - 1;
            foreach (var trail in world.Trails)
            {
                while (bodyIndex < bodies.Count && bodies[bodyIndex].Id < trail.Id)
                { bodyIndex++; }
                if (bodyIndex == bodies.Count || bodies[bodyIndex].Id != trail.Id || !bodies[bodyIndex++].Dynamic ||
                    trail.Poses.Count != count || (trail.SettledA == 0 && trail.SettledB == 0) ||
                    !ValidStamp(trail.PushedA, trail.SettledA, lastTick) || !ValidStamp(trail.PushedB, trail.SettledB, lastTick))
                { throw new ProtocolException("InvalidMessage", "Invalid physics trail body."); }
                for (int i = 0; i < count; i += 7)
                {
                    var v = trail.Poses;
                    float norm = new Quaternion(v[i + 3], v[i + 4], v[i + 5], v[i + 6]).LengthSquared();
                    if (!BodyDefinition.Finite(new Vector3(v[i], v[i + 1], v[i + 2])) || !BodyDefinition.Finite(norm) ||
                        Math.Abs(norm - 1f) > .01f)
                    { throw new ProtocolException("InvalidMessage", "Invalid physics trail pose."); }
                }
            }
        }

        private static bool ValidStamp(long push, long settled, long last) =>
            push == 0 && settled == 0 || push > 0 && push <= settled && settled <= last && settled - push <= MaximumPushRewindSteps;
    }
}
