using System;
using System.Collections.Generic;
using System.Numerics;
using AiNative.Physics;

namespace AiNative.PhysicsSandbox
{
    internal static class ArenaCourt
    {
        private static readonly float[] SpawnOffsets = { 0, 1.5f, -1.5f };

        // 四个 3 × 3 洞口以 (±6, ±6) 为中心。盒体尺寸使用半边长。
        internal static void Build(IPhysicsWorld world)
        {
            ulong id = 0;
            void Box(Vector3 position, Vector3 halfSize)
            {
                world.Add(new BodyDefinition(++id, ShapeKind.Box, false, halfSize, position, Quaternion.Identity));
            }
            void Floor(float left, float right, float near, float far) =>
                Box(new Vector3((left + right) / 2, -.5f, (near + far) / 2),
                    new Vector3((right - left) / 2, .5f, (far - near) / 2));

            const float holeCenter = 6, holeHalfWidth = 1.5f;
            const float inner = holeCenter - holeHalfWidth, outer = holeCenter + holeHalfWidth;
            Floor(-12, 12, -12, -outer);
            Floor(-12, 12, -inner, inner);
            Floor(-12, 12, outer, 12);
            for (int side = -1; side <= 1; side += 2)
            {
                float z = side * holeCenter;
                Floor(-12, -outer, z - holeHalfWidth, z + holeHalfWidth);
                Floor(-inner, inner, z - holeHalfWidth, z + holeHalfWidth);
                Floor(outer, 12, z - holeHalfWidth, z + holeHalfWidth);
            }
            // 加高碰撞护栏，让空中刚体和滚动球都留在场内。
            Box(new Vector3(-12.25f, 4, 0), new Vector3(.25f, 5, 12.5f));
            Box(new Vector3(12.25f, 4, 0), new Vector3(.25f, 5, 12.5f));
            Box(new Vector3(0, 4, -12.25f), new Vector3(12, 5, .25f));
            Box(new Vector3(0, 4, 12.25f), new Vector3(12, 5, .25f));
        }

        internal static Vector3 Spawn(int seat, IReadOnlyList<ObservedBody> bodies)
        {
            const float height = ArenaRules.PlayerRadius + .05f;
            // 各席出生时面向实地通道，复活时选择附近空闲的地面。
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
            // 九个候选点都被占用时，将球放在最低的障碍物上方。
            return lowest;
        }
    }
}
