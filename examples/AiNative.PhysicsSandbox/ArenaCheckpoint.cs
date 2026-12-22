using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using AiNative.Physics;

namespace AiNative.PhysicsSandbox
{
    public readonly struct ArenaPlayer
    {
        public ArenaPlayer(int seat, int lives, ulong bodyId, int stickX, int stickZ, long nextJumpTick = 0)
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

        /// <summary>从文件适配传入的值重建独立检查点。核对原生内容和诊断帧后才发布。</summary>
        public static ArenaCheckpoint FromSnapshot(IPhysicsWorldFactory factory, ArenaRules rules, long tick, long? outcomeTick, ulong nextId,
            ulong randomState, int forfeits, IReadOnlyList<ArenaPlayer> players, PhysicsSnapshot physics,
            IReadOnlyList<ulong> removed, IReadOnlyList<(ulong Id, ShapeKind Shape, Vector3 Position)> added,
            IReadOnlyList<BodyState> bodies)
        {
            var roster = players.ToArray();
            var seats = roster.Select(player => player.Seat).ToArray();
            ArenaSimulation.ValidateSeats(seats);
            if (!seats.SequenceEqual(seats.OrderBy(seat => seat)))
            {
                throw new ArgumentException("Seats must be in ascending order.", nameof(players));
            }
            foreach (var player in roster)
            {
                _ = ArenaRules.StickImpulse(player.StickX, player.StickZ);
                if (player.Lives < 0 || player.Lives > ArenaRules.StartingLives ||
                    (player.NextJumpTick != 0 && (player.NextJumpTick <= ArenaRules.JumpCooldownSteps ||
                        player.NextJumpTick - ArenaRules.JumpCooldownSteps > tick)) ||
                    (player.Lives == 0 ? player.BodyId != 0 || player.StickX != 0 || player.StickZ != 0 : player.BodyId == 0))
                {
                    throw new ArgumentException("Invalid arena player.", nameof(players));
                }
            }
            var living = roster.Where(player => player.Lives > 0).Select(player => player.BodyId).ToArray();
            if (tick < 0 || outcomeTick.HasValue != (living.Length <= 1) || outcomeTick <= 0 || outcomeTick > tick ||
                (forfeits & ~seats.Aggregate(0, (mask, seat) => mask | 1 << seat)) != 0)
            {
                throw new ArgumentException("Invalid arena outcome.");
            }

            var physical = bodies.ToArray();
            var visible = new HashSet<ulong>();
            ulong previous = 0;
            foreach (var body in physical)
            {
                if (body.Id <= previous || body.Id >= nextId || body.Dynamic != (body.Id > ArenaRules.SceneryBodies))
                {
                    throw new ArgumentException("Invalid arena body.", nameof(bodies));
                }
                visible.Add(body.Id);
                previous = body.Id;
            }
            if (!Enumerable.Range(1, ArenaRules.SceneryBodies).All(id => visible.Contains((ulong)id)))
            {
                throw new ArgumentException("Incomplete arena scenery.", nameof(bodies));
            }
            var removals = removed.ToArray();
            foreach (ulong id in removals)
            {
                if (id <= ArenaRules.SceneryBodies || !visible.Remove(id))
                {
                    throw new ArgumentException("Invalid removal.", nameof(removed));
                }
            }
            var additions = new List<BodyDefinition>();
            foreach (var body in added)
            {
                bool player = living.Contains(body.Id);
                if (body.Id <= previous || body.Id >= nextId || (player && body.Shape != ShapeKind.Sphere))
                {
                    throw new ArgumentException("Invalid addition.", nameof(added));
                }
                additions.Add(player ? ArenaSimulation.PlayerBall(body.Id, body.Position)
                    : ArenaSimulation.NeutralBody(body.Id, body.Shape, body.Position));
                visible.Add(body.Id);
                previous = body.Id;
            }
            if (living.Distinct().Count() != living.Length ||
                living.Any(id => id <= ArenaRules.SceneryBodies || !visible.Contains(id)) ||
                visible.Count - living.Length - ArenaRules.SceneryBodies > rules.NeutralLimit)
            {
                throw new ArgumentException("Inconsistent arena roster.", nameof(players));
            }
            factory.ValidateSnapshot(physics, Array.AsReadOnly(physical));
            return new ArenaCheckpoint(rules, tick, outcomeTick, nextId, randomState, forfeits,
                Array.AsReadOnly(roster), physics, Array.AsReadOnly(removals), additions.AsReadOnly(), Array.AsReadOnly(physical));
        }

        public IReadOnlyList<BodyState>? PhysicalBodies { get; }
        internal ArenaRules Rules { get; }
        public long Tick { get; }
        public long? OutcomeTick { get; }
        public ulong NextId { get; }
        public ulong RandomState { get; }
        public int Forfeits { get; }
        public IReadOnlyList<ArenaPlayer> Players { get; }
        public PhysicsSnapshot Physics { get; }
        public IReadOnlyList<ulong> Removed { get; }
        public IReadOnlyList<BodyDefinition> Added { get; }
    }
}
