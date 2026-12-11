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
        // 同时限制 Unity 主线程的解码开销和公开协议的帧大小。
        public const int ArenaPredictionBodyLimit = 128;
        public const string MatchVersion = "3";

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
            if (command.Generation == 0 || command.Action != SandboxAction.StartMatch || command.HasTargetTick ||
                command.StickX != 0 || command.StickZ != 0)
            { throw new ProtocolException("InvalidMessage", "Invalid arena start command."); }
            return command;
        }

        public static World CreateWorld(IReadOnlyList<ObservedBody> bodies, ulong generation, bool paused, bool prediction)
        {
            var world = new World { Generation = generation, Paused = paused };
            bool includeMotion = prediction && bodies.Count <= ArenaPredictionBodyLimit;
            foreach (var body in bodies)
            {
                world.Ids.Add(body.Id);
                world.Flags.Add((body.Shape == ShapeKind.Box ? 1u : 0u) | (body.Dynamic ? 2u : 0u) |
                    (includeMotion && body.Active ? 4u : 0u) | (body.Motion == BodyMotion.DynamicLinearCast ? 8u : 0u));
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
            if (predictive && (world.Ids.Count > ArenaPredictionBodyLimit || world.PredictionMotion.Count != world.Ids.Count * 9))
            { throw new ProtocolException("InvalidMessage", "Invalid prediction motion count."); }
            var result = new ObservedBody[world.Ids.Count];
            var values = world.Transforms;
            for (int i = 0; i < result.Length; ++i)
            {
                uint flags = world.Flags[i];
                bool dynamic = (flags & 2) != 0;
                bool linearCast = (flags & 8) != 0;
                if ((linearCast && !dynamic) || (!predictive && (flags & 4) != 0) || world.Ids[i] == 0 || (i > 0 && world.Ids[i - 1] >= world.Ids[i]) || flags > 15)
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
                        linearCast ? BodyMotion.DynamicLinearCast : dynamic ? BodyMotion.Dynamic : BodyMotion.Static, size, position, rotation,
                        predictive ? motion[m + 6] : 1, predictive ? motion[m + 7] : 0.5f, predictive ? motion[m + 8] : 0);
                    result[i] = new ObservedBody(definition, position, rotation, velocity, spin, (world.Flags[i] & 4) != 0);
                }
                catch (ArgumentException error) { throw new ProtocolException("InvalidMessage", error.Message); }
            }
            ValidateArena(world, result);
            bodies = result;
            return world;
        }

        private static void ValidateArena(World world, ObservedBody[] bodies)
        {
            if (world.Players.Count < 2 || world.Players.Count > 4)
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
    }
}
