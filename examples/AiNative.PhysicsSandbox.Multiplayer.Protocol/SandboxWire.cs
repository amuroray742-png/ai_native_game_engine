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
        public static Command ReadCommand(ByteString data)
        {
            if (!WireValidation.TryValidate(data.Span, Command.Descriptor, 2))
            { throw new ProtocolException("InvalidMessage", "Invalid sandbox command."); }
            var command = Command.Parser.ParseFrom(data);
            bool needsTarget = command.Action == SandboxAction.Remove || command.Action == SandboxAction.PushX || command.Action == SandboxAction.PushY;
            if (!command.HasGeneration || command.Generation == 0 || command.Action == SandboxAction.None ||
                command.HasTarget != needsTarget || (needsTarget && command.Target == 0))
            { throw new ProtocolException("InvalidMessage", "Invalid sandbox command fields."); }
            return command;
        }

        public static ByteString EncodeWorld(IReadOnlyList<ObservedBody> bodies, ulong generation, bool paused)
        {
            var world = new World { Generation = generation, Paused = paused };
            foreach (var body in bodies)
            {
                world.Ids.Add(body.Id);
                world.Flags.Add((body.Shape == ShapeKind.Box ? 1u : 0u) | (body.Dynamic ? 2u : 0u));
                Write(world, body.Size);
                Write(world, body.Position);
                world.Transforms.Add(body.Rotation.X);
                world.Transforms.Add(body.Rotation.Y);
                world.Transforms.Add(body.Rotation.Z);
                world.Transforms.Add(body.Rotation.W);
            }
            return world.ToByteString();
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
            var result = new ObservedBody[world.Ids.Count];
            var values = world.Transforms;
            for (int i = 0; i < result.Length; ++i)
            {
                if (world.Ids[i] == 0 || (i > 0 && world.Ids[i - 1] >= world.Ids[i]) || world.Flags[i] > 3)
                { throw new ProtocolException("InvalidMessage", "Invalid sandbox body."); }
                int j = i * 10;
                var size = new Vector3(values[j], values[j + 1], values[j + 2]);
                var position = new Vector3(values[j + 3], values[j + 4], values[j + 5]);
                var rotation = new Quaternion(values[j + 6], values[j + 7], values[j + 8], values[j + 9]);
                try
                {
                    var definition = new BodyDefinition(world.Ids[i], (world.Flags[i] & 1) == 0 ? ShapeKind.Sphere : ShapeKind.Box,
                        (world.Flags[i] & 2) != 0, size, position, rotation);
                    result[i] = new ObservedBody(definition, position, rotation, Vector3.Zero, Vector3.Zero, false);
                }
                catch (ArgumentException error) { throw new ProtocolException("InvalidMessage", error.Message); }
            }
            bodies = result;
            return world;
        }
    }
}
