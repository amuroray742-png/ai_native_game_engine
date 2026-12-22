using System;
using System.Numerics;

namespace AiNative.PhysicsSandbox
{
    public sealed class ArenaRules
    {
        public const int TicksPerSecond = 60;
        public const int JumpCooldownSteps = 5 * TicksPerSecond;
        public static readonly Vector3 JumpImpulse = new Vector3(0, 6, 0);
        public const int StartingLives = 5;
        public const int MaxPlayers = 4;
        internal const int SceneryBodies = 13;
        internal const float PlayerRadius = .55f;
        internal const float FallHeight = -1f;

        /// <summary>只比较冷却与将消费输入的目标步。存活、退赛和终局由调用方判断。</summary>
        public static bool JumpReady(long targetTick, long nextJumpTick) => targetTick >= nextJumpTick;

        public ArenaRules(int dropIntervalSteps = 300, int maxDropBatch = 12, int neutralLimit = 60)
        {
            if (dropIntervalSteps <= 0)
            { throw new ArgumentOutOfRangeException(nameof(dropIntervalSteps)); }
            if (maxDropBatch <= 0)
            { throw new ArgumentOutOfRangeException(nameof(maxDropBatch)); }
            if (neutralLimit < 0 || neutralLimit > 1024 - SceneryBodies - MaxPlayers)
            { throw new ArgumentOutOfRangeException(nameof(neutralLimit)); }
            DropIntervalSteps = dropIntervalSteps;
            MaxDropBatch = maxDropBatch;
            NeutralLimit = neutralLimit;
        }

        public int DropIntervalSteps { get; }
        public int MaxDropBatch { get; }
        public int NeutralLimit { get; }

        /// <summary>一个物理步的水平冲量。输入为单位圆内放大 100 倍的整数坐标。</summary>
        public static Vector3 StickImpulse(int x, int z)
        {
            if (x < -100 || x > 100 || z < -100 || z > 100 || x * x + z * z > 10000)
            { throw new ArgumentOutOfRangeException(nameof(x), "摇杆超出单位圆。"); }
            const float force = 12f;
            return new Vector3(x, 0, z) * (force / (100f * TicksPerSecond));
        }
    }
}
