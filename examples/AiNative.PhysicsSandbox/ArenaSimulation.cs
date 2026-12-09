using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using AiNative.Core;
using AiNative.Physics;

namespace AiNative.PhysicsSandbox
{
    public sealed class ArenaSimulation : IDisposable
    {
        private readonly ArenaRules _rules;
        private readonly IPhysicsWorld _world;
        private readonly DeterministicRandom _random;
        private readonly ArenaPlayer[] _players;
        // Rules publish these changes at the end of the tick. Jolt consumes them immediately
        // before its next update so every native checkpoint has a settled contact cache.
        private readonly List<ulong> _removed = new List<ulong>();
        private readonly List<BodyDefinition> _added = new List<BodyDefinition>();
        private ulong _nextId;
        private int _forfeits;

        private ArenaSimulation(IPhysicsWorld world, ArenaRules rules, ArenaPlayer[] players, ulong seed, ulong nextId)
        {
            _world = world;
            _rules = rules;
            _players = players;
            _random = new DeterministicRandom(seed);
            _nextId = nextId;
            Bodies = world.GetBodies();
        }

        public long Tick { get; private set; }
        public long? OutcomeTick { get; private set; }
        public int WinnerSeat
        {
            get
            {
                if (!OutcomeTick.HasValue)
                { return -1; }
                foreach (var player in _players)
                {
                    if (player.Lives > 0)
                    { return player.Seat; }
                }
                return -1;
            }
        }
        public IReadOnlyList<ArenaPlayer> Players => Array.AsReadOnly((ArenaPlayer[])_players.Clone());
        public IReadOnlyList<ObservedBody> Bodies { get; private set; }

        public static ArenaSimulation Create(IPhysicsWorldFactory factory, IReadOnlyList<int> seats, ulong seed, ArenaRules rules)
        {
            if (rules == null)
            { throw new ArgumentNullException(nameof(rules)); }
            if (seats.Count < 2 || seats.Count > ArenaRules.MaxPlayers ||
                seats.Any(seat => seat < 0 || seat >= ArenaRules.MaxPlayers) || seats.Distinct().Count() != seats.Count)
            { throw new ArgumentException("球赛需要 2 到 4 个互不重复的有效席位。", nameof(seats)); }
            var world = factory.Create();
            try
            {
                ArenaCourt.Build(world);
                var players = new ArenaPlayer[seats.Count];
                ulong id = ArenaRules.SceneryBodies + 1;
                int index = 0;
                foreach (int seat in seats.OrderBy(value => value))
                {
                    world.Add(PlayerBall(id, ArenaCourt.Spawn(seat, Array.Empty<ObservedBody>())));
                    players[index++] = new ArenaPlayer(seat, ArenaRules.StartingLives, id++, 0, 0);
                }
                return new ArenaSimulation(world, rules, players, seed, id);
            }
            catch { world.Dispose(); throw; }
        }

        private static BodyDefinition PlayerBall(ulong id, Vector3 position) => new BodyDefinition(
            id, ShapeKind.Sphere, true, new Vector3(ArenaRules.PlayerRadius), position, Quaternion.Identity);

        public ArenaCheckpoint Capture() => new ArenaCheckpoint(_rules, Tick, OutcomeTick, _nextId,
            _random.State, _forfeits, Players, _world.Capture(), _removed.ToArray(), _added.ToArray());

        public static ArenaSimulation Restore(IPhysicsWorldFactory factory, ArenaCheckpoint checkpoint)
        {
            var world = factory.Restore(checkpoint.Physics);
            try
            {
                var game = new ArenaSimulation(world, checkpoint.Rules, checkpoint.Players.ToArray(), checkpoint.RandomState,
                    checkpoint.NextId)
                { Tick = checkpoint.Tick, OutcomeTick = checkpoint.OutcomeTick, _forfeits = checkpoint.Forfeits };
                game._removed.AddRange(checkpoint.Removed);
                game._added.AddRange(checkpoint.Added);
                if (game._removed.Count != 0 || game._added.Count != 0)
                {
                    var visible = new List<ObservedBody>(game.Bodies);
                    visible.RemoveAll(body => game._removed.Contains(body.Id));
                    foreach (var definition in game._added)
                    { visible.Add(NewBody(definition)); }
                    game.Bodies = visible.AsReadOnly();
                }
                return game;
            }
            catch { world.Dispose(); throw; }
        }

        private int PlayerIndex(int seat)
        {
            int index = Array.FindIndex(_players, p => p.Seat == seat);
            if (index < 0)
            { throw new ArgumentOutOfRangeException(nameof(seat)); }
            return index;
        }

        public void SetStick(int seat, int x, int z)
        {
            _ = ArenaRules.StickImpulse(x, z);
            int index = PlayerIndex(seat);
            var player = _players[index];
            if (player.Lives > 0)
            { _players[index] = new ArenaPlayer(seat, player.Lives, player.BodyId, x, z, player.NextJumpTick); }
        }

        /// <summary>下一步统一处理本步的离场和落洞，保证同一步同时出局可以形成平局。</summary>
        public void Forfeit(int seat)
        {
            _ = PlayerIndex(seat);
            _forfeits |= 1 << seat;
        }

        public void Step() => Step(0);

        public void Step(int jumpingSeats)
        {
            Tick = checked(Tick + 1);
            if (OutcomeTick.HasValue)
            { return; }

            foreach (ulong id in _removed)
            { _world.Remove(id); }
            foreach (var definition in _added)
            { _world.Add(definition); }
            _removed.Clear();
            _added.Clear();
            for (int i = 0; i < _players.Length; i++)
            {
                var player = _players[i];
                int bit = 1 << player.Seat;
                if (player.Lives == 0 || (_forfeits & bit) != 0)
                { continue; }
                if ((jumpingSeats & bit) != 0 && Tick >= player.NextJumpTick)
                {
                    _world.ApplyImpulse(player.BodyId, ArenaRules.JumpImpulse);
                    _players[i] = new ArenaPlayer(player.Seat, player.Lives, player.BodyId, player.StickX,
                        player.StickZ, Tick + ArenaRules.JumpCooldownSteps);
                }
                if (player.StickX != 0 || player.StickZ != 0)
                { _world.ApplyImpulse(player.BodyId, ArenaRules.StickImpulse(player.StickX, player.StickZ)); }
            }
            _world.Step(1f / ArenaRules.TicksPerSecond);
            Bodies = _world.GetBodies();

            var visible = SettleFallsAndForfeits();
            int survivors = _players.Count(p => p.Lives > 0);
            if (survivors <= 1)
            { OutcomeTick = Tick; }
            else if (Tick % _rules.DropIntervalSteps == 0)
            {
                visible ??= new List<ObservedBody>(Bodies);
                DropNeutralBodies(visible, survivors);
            }
            if (visible != null)
            { Bodies = visible.AsReadOnly(); }
        }

        private static ObservedBody NewBody(BodyDefinition definition) => new ObservedBody(definition,
            definition.Position, definition.Rotation, Vector3.Zero, Vector3.Zero, true);

        private void Spawn(BodyDefinition definition, List<ObservedBody> visible)
        {
            _added.Add(definition);
            visible.Add(NewBody(definition));
        }

        private List<ObservedBody>? SettleFallsAndForfeits()
        {
            List<ObservedBody>? visible = null;
            foreach (var body in Bodies)
            {
                if (!body.Dynamic)
                { continue; }
                bool fell = body.Position.Y <= ArenaRules.FallHeight;
                if (!fell && _forfeits == 0)
                { continue; }
                int owner = Array.FindIndex(_players, p => p.BodyId == body.Id);
                bool forfeited = owner >= 0 && (_forfeits & (1 << _players[owner].Seat)) != 0;
                if (!fell && !forfeited)
                { continue; }
                _removed.Add(body.Id);
                visible ??= new List<ObservedBody>(Bodies);
                visible.Remove(body);
                if (owner < 0)
                { continue; }
                var player = _players[owner];
                int lives = forfeited ? 0 : player.Lives - 1;
                ulong bodyId = 0;
                if (lives > 0)
                {
                    bodyId = checked(_nextId++);
                    Spawn(PlayerBall(bodyId, ArenaCourt.Spawn(player.Seat, visible)), visible);
                }
                _players[owner] = new ArenaPlayer(player.Seat, lives, bodyId,
                    lives == 0 ? 0 : player.StickX, lives == 0 ? 0 : player.StickZ, player.NextJumpTick);
            }
            _forfeits = 0;
            return visible;
        }

        private void DropNeutralBodies(List<ObservedBody> bodies, int survivors)
        {
            int neutrals = bodies.Count - ArenaRules.SceneryBodies - survivors;
            int free = _rules.NeutralLimit - neutrals;
            if (free == 0)
            { return; }
            int drawn = 1 + (int)(_random.NextUInt64() % (uint)_rules.MaxDropBatch);
            int count = Math.Min(free, drawn);
            for (int i = 0; i < count; i++)
            {
                ShapeKind shape = (_random.NextUInt64() & 1) == 0 ? ShapeKind.Sphere : ShapeKind.Box;
                int x = 2 * ((int)(_random.NextUInt64() % 11) - 5);
                int z = 2 * ((int)(_random.NextUInt64() % 11) - 5);
                float y = 5;
                foreach (var body in bodies)
                {
                    if (body.Dynamic && Math.Abs(body.Position.X - x) < 1.7f && Math.Abs(body.Position.Z - z) < 1.7f)
                    { y = Math.Max(y, body.Position.Y + 1.7f); }
                }
                Spawn(new BodyDefinition(checked(_nextId++), shape, true, new Vector3(.45f),
                    new Vector3(x, y, z), Quaternion.Identity), bodies);
            }
        }

        public void Dispose() => _world.Dispose();
    }
}
