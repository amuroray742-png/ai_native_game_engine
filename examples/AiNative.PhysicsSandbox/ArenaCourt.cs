using System;
using System.Collections.Generic;
using System.Numerics;
using AiNative.Physics;

namespace AiNative.PhysicsSandbox
{
    internal static class ArenaCourt
    {
        private static readonly float[] SpawnOffsets = { 0, 1.5f, -1.5f };

        // The four 4 x 4 openings are centred at (±6, ±6). Boxes use half extents.
        internal static void Build(IPhysicsWorld world)
        {
            ulong id = 0;
            void Box(Vector3 position, Vector3 halfSize)
            {
                world.Add(new BodyDefinition(++id, ShapeKind.Box, false, halfSize, position, Quaternion.Identity));
            }
            void Floor(float x, float z, float halfX, float halfZ) =>
                Box(new Vector3(x, -.5f, z), new Vector3(halfX, .5f, halfZ));

            Floor(0, -10, 12, 2);
            Floor(0, 0, 12, 4);
            Floor(0, 10, 12, 2);
            for (int z = -6; z <= 6; z += 12)
            {
                Floor(-10, z, 2, 2);
                Floor(0, z, 4, 2);
                Floor(10, z, 2, 2);
            }
            // High rails contain airborne bodies as well as rolling balls.
            Box(new Vector3(-12.25f, 4, 0), new Vector3(.25f, 5, 12.5f));
            Box(new Vector3(12.25f, 4, 0), new Vector3(.25f, 5, 12.5f));
            Box(new Vector3(0, 4, -12.25f), new Vector3(12, 5, .25f));
            Box(new Vector3(0, 4, 12.25f), new Vector3(12, 5, .25f));
        }

        internal static Vector3 Spawn(int seat, IReadOnlyList<ObservedBody> bodies)
        {
            const float height = ArenaRules.PlayerRadius + .05f;
            // Each seat starts facing a solid lane. Pick nearby clear ground on respawn.
            var start = seat switch
            {
                0 => new Vector3(-6, height, 0),
                1 => new Vector3(6, height, 0),
                2 => new Vector3(0, height, -6),
                _ => new Vector3(0, height, 6)
            };
            var lowest = start;
            lowest.Y = float.MaxValue;
            foreach (float offsetZ in SpawnOffsets)
            {
                foreach (float offsetX in SpawnOffsets)
                {
                    float x = start.X + offsetX;
                    float z = start.Z + offsetZ;
                    var candidate = new Vector3(x, height, z);
                    foreach (var body in bodies)
                    {
                        if (!body.Dynamic)
                        { continue; }
                        float radius = body.Shape == ShapeKind.Box ? body.Size.Length() : body.Size.X;
                        float clearance = radius + ArenaRules.PlayerRadius + .05f;
                        float dx = body.Position.X - x;
                        float dz = body.Position.Z - z;
                        if (dx * dx + dz * dz < clearance * clearance && body.Position.Y >= -radius)
                        { candidate.Y = Math.Max(candidate.Y, body.Position.Y + clearance); }
                    }
                    if (candidate.Y == height)
                    { return candidate; }
                    if (candidate.Y < lowest.Y)
                    { lowest = candidate; }
                }
            }
            // All nine pads are occupied. Place the ball just above the lowest obstruction.
            return lowest;
        }
    }
}
