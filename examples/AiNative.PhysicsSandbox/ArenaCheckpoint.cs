using System.Collections.Generic;
using AiNative.Physics;

namespace AiNative.PhysicsSandbox
{
    public readonly struct ArenaPlayer
    {
        internal ArenaPlayer(int seat, int lives, ulong bodyId, int stickX, int stickZ, long nextJumpTick = 0)
        {
            Seat = seat;
            Lives = lives;
            BodyId = bodyId;
            StickX = stickX;
            StickZ = stickZ;
            NextJumpTick = nextJumpTick;
        }

        public int Seat { get; }
        public int Lives { get; }
        public ulong BodyId { get; }
        public int StickX { get; }
        public int StickZ { get; }
        public long NextJumpTick { get; }
    }

    /// <summary>一次完整物理步结束时的独立状态，包含下一批掉落所用的随机状态。</summary>
    public sealed class ArenaCheckpoint
    {
        internal ArenaCheckpoint(ArenaRules rules, long tick, long? outcomeTick, ulong nextId, ulong randomState,
            int forfeits, IReadOnlyList<ArenaPlayer> players, PhysicsSnapshot physics,
            IReadOnlyList<ulong> removed, IReadOnlyList<BodyDefinition> added, IReadOnlyList<BodyState>? physicalBodies)
        {
            Rules = rules;
            Tick = tick;
            OutcomeTick = outcomeTick;
            NextId = nextId;
            RandomState = randomState;
            Forfeits = forfeits;
            Players = players;
            Physics = physics;
            Removed = removed;
            Added = added;
            PhysicalBodies = physicalBodies;
        }

        internal IReadOnlyList<BodyState>? PhysicalBodies { get; }
        internal ArenaRules Rules { get; }
        internal long Tick { get; }
        internal long? OutcomeTick { get; }
        internal ulong NextId { get; }
        internal ulong RandomState { get; }
        internal int Forfeits { get; }
        internal IReadOnlyList<ArenaPlayer> Players { get; }
        internal PhysicsSnapshot Physics { get; }
        internal IReadOnlyList<ulong> Removed { get; }
        internal IReadOnlyList<BodyDefinition> Added { get; }
    }
}
