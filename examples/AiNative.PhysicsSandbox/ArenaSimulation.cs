using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using AiNative.Core;
using AiNative.Physics;

namespace AiNative.PhysicsSandbox
{
    public sealed class ArenaSimulation : IGameSimulation<ArenaInput, ArenaView, ArenaCheckpoint>
    {
        private readonly ArenaRules _rules;
        private readonly IPhysicsWorld _world;
        private DeterministicRandom _random;
        private int _jumpingSeats;
        private readonly ArenaPlayer[] _players;
        // 规则在步末发布这些变更。Jolt 在下一次更新前才应用它们，
        // 因此每份原生检查点都位于碰撞接触缓存已结算的边界。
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
        public IReadOnlyList<PhysicsContact> LastStepContacts { get; private set; } = Array.Empty<PhysicsContact>();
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

        public static ArenaSimulation Create(IPhysicsWorldFactory factory, IReadOnlyList<int> seats, ulong seed, ArenaRules rules, int workerThreads = 0)
        {
            if (rules == null)
            { throw new ArgumentNullException(nameof(rules)); }
            ValidateSeats(seats);
            var world = factory.Create(workerThreads);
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

        public static void ValidateSeats(IReadOnlyList<int> seats)
        {
            if (seats.Count < 2 || seats.Count > ArenaRules.MaxPlayers ||
                seats.Any(seat => seat < 0 || seat >= ArenaRules.MaxPlayers) || seats.Distinct().Count() != seats.Count)
            { throw new ArgumentException("球赛需要 2 到 4 个互不重复的有效席位。", nameof(seats)); }
        }

        internal static BodyDefinition PlayerBall(ulong id, Vector3 position) => new BodyDefinition(
            id, ShapeKind.Sphere, BodyMotion.DynamicLinearCast, new Vector3(ArenaRules.PlayerRadius), position, Quaternion.Identity);

        internal static BodyDefinition NeutralBody(ulong id, ShapeKind shape, Vector3 position) =>
            new BodyDefinition(id, shape, true, new Vector3(.45f), position, Quaternion.Identity);

        /// <summary>捕获物理世界和仍待应用的规则变更，供回算重建下一步的完整起点。</summary>
        public ArenaCheckpoint Capture() => Capture(null);

        private ArenaCheckpoint Capture(IReadOnlyList<BodyState>? physicalBodies) => new ArenaCheckpoint(_rules, Tick, OutcomeTick, _nextId,
            _random.State, _forfeits, Players, _world.Capture(), Array.AsReadOnly(_removed.ToArray()), Array.AsReadOnly(_added.ToArray()),
            physicalBodies == null ? null : Array.AsReadOnly(physicalBodies.ToArray()));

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
                // 恢复后首帧补上待增删的显示对象，原生世界仍停在检查点。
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

        public void Step(int jumpingSeats) => StepPhysics(jumpingSeats);

        private IReadOnlyList<PhysicsContact> StepPhysics(int jumpingSeats)
        {
            Tick = checked(Tick + 1);
            if (OutcomeTick.HasValue)
            { return LastStepContacts = Array.Empty<PhysicsContact>(); }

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
                if ((jumpingSeats & bit) != 0 && ArenaRules.JumpReady(Tick, player.NextJumpTick))
                {
                    _world.ApplyImpulse(player.BodyId, ArenaRules.JumpImpulse);
                    _players[i] = new ArenaPlayer(player.Seat, player.Lives, player.BodyId, player.StickX,
                        player.StickZ, Tick + ArenaRules.JumpCooldownSteps);
                }
                if (player.StickX != 0 || player.StickZ != 0)
                { _world.ApplyImpulse(player.BodyId, ArenaRules.StickImpulse(player.StickX, player.StickZ)); }
            }
            var contacts = _world.Step(1f / ArenaRules.TicksPerSecond);
            Bodies = _world.GetBodies();

            // 先结清本步全部落洞和弃权，再统计存活席位，以同一步的完整结果判定胜负。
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
            LastStepContacts = contacts;
            return contacts;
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
                Spawn(NeutralBody(checked(_nextId++), shape, new Vector3(x, y, z)), bodies);
            }
        }

        CommandResult IGameSimulation<ArenaInput, ArenaView, ArenaCheckpoint>.Execute(ArenaInput input, DeterministicRandom random)
        {
            if (OutcomeTick.HasValue)
            { return CommandResult.Rejected("MatchFinished"); }
            int index = Array.FindIndex(_players, player => player.Seat == input.Seat);
            if (index < 0)
            { return CommandResult.Rejected("UnknownSeat"); }
            if (_players[index].Lives == 0)
            { return CommandResult.Rejected("PlayerEliminated"); }
            SetStick(input.Seat, input.StickX, input.StickZ);
            if (input.Jump)
            { _jumpingSeats |= 1 << input.Seat; }
            return CommandResult.Accepted();
        }

        IReadOnlyList<GameEvent> IGameSimulation<ArenaInput, ArenaView, ArenaCheckpoint>.Advance(StepContext context)
        {
            _random = context.Random;
            var contacts = StepPhysics(_jumpingSeats);
            _jumpingSeats = 0;
            return contacts.Select(contact => (GameEvent)new ArenaContact(contact)).ToArray();
        }

        public ArenaView GetState() => new ArenaView(Tick, OutcomeTick, WinnerSeat, Players, Bodies);

        // 文件保存额外记录待增删对象生效前的刚体列表，用于诊断。
        // 联机回算使用同样的完整检查点，无需这份诊断列表。
        ArenaCheckpoint IGameSimulation<ArenaInput, ArenaView, ArenaCheckpoint>.ExportState() => Capture(_world.GetBodies());

        public void Dispose() => _world.Dispose();
    }
}
