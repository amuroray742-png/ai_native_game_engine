using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using AiNative.Core;
using AiNative.Hosting;
using AiNative.Physics;

namespace AiNative.PhysicsSandbox.Hosting
{
    internal static class ArenaData
    {
        internal static int[] Seats(JsonElement config)
        {
            int[] seats = ProtocolJson.Array(config.GetProperty("seats"), "$.configuration.seats")
                .Select(seat => ProtocolJson.Int32(seat, "$.configuration.seats[]")).OrderBy(seat => seat).ToArray();
            return seats;
        }

        internal static ArenaInput ReadCommand(JsonElement value)
        {
            ProtocolJson.Object(value, "$.command", "type", "seat", "stickX", "stickZ", "jump");
            JsonData.Require(ProtocolJson.String(value.GetProperty("type"), "$.command.type") == "Input", "InvalidProtocol", "$.command.type");
            return new ArenaInput(Integer(value, "seat"), Integer(value, "stickX"), Integer(value, "stickZ"),
                Boolean(value.GetProperty("jump")));
        }

        internal static void WriteCommand(Utf8JsonWriter writer, ArenaInput input)
        {
            writer.WriteStartObject();
            writer.WriteString("type", "Input");
            writer.WriteNumber("seat", input.Seat);
            writer.WriteNumber("stickX", input.StickX);
            writer.WriteNumber("stickZ", input.StickZ);
            writer.WriteBoolean("jump", input.Jump);
            writer.WriteEndObject();
        }

        internal static ArenaCheckpoint ReadState(JsonElement value, string backend, ArenaRules rules, int[] seats)
        {
            ProtocolJson.Object(value, "$.state", "tick", "outcomeTick", "nextId", "randomState", "players",
                "forfeits", "physics", "bodies", "removed", "added");
            long tick = Long(value, "tick");
            long? outcomeTick = value.GetProperty("outcomeTick").ValueKind == JsonValueKind.Null ? null : Long(value, "outcomeTick");
            ulong nextId = Unsigned(value, "nextId");
            var players = ReadPlayers(value, seats, tick);
            int survivors = players.Count(p => p.Lives > 0);
            JsonData.Require(outcomeTick.HasValue == (survivors <= 1) && (!outcomeTick.HasValue || (outcomeTick > 0 && outcomeTick <= tick)),
                "InvalidState", "$.state.outcomeTick");
            int forfeits = Integer(value, "forfeits");
            int participating = seats.Aggregate(0, (mask, seat) => mask | 1 << seat);
            JsonData.Require((forfeits & ~participating) == 0, "InvalidState", "$.state.forfeits");
            var physics = ReadPhysics(value.GetProperty("physics"), backend);
            var bodies = ReadPhysicalBodies(value.GetProperty("bodies"));
            var (removed, added) = ReadPendingChanges(value, bodies, players, rules.NeutralLimit, nextId);
            return new ArenaCheckpoint(rules, tick, outcomeTick, nextId, Unsigned(value, "randomState"), forfeits,
                players, physics, removed, added, bodies);
        }

        private static IReadOnlyList<ArenaPlayer> ReadPlayers(JsonElement value, int[] seats, long tick)
        {
            var players = new List<ArenaPlayer>();
            foreach (var entry in ProtocolJson.Array(value.GetProperty("players"), "$.state.players"))
            {
                ProtocolJson.Object(entry, "$.player", "seat", "lives", "bodyId", "stickX", "stickZ", "nextJumpTick");
                var player = new ArenaPlayer(Integer(entry, "seat"), Integer(entry, "lives"), Unsigned(entry, "bodyId"),
                    Integer(entry, "stickX"), Integer(entry, "stickZ"), Long(entry, "nextJumpTick"));
                _ = ArenaRules.StickImpulse(player.StickX, player.StickZ);
                JsonData.Require(player.Lives >= 0 && player.Lives <= ArenaRules.StartingLives &&
                    (player.NextJumpTick == 0 || (player.NextJumpTick > ArenaRules.JumpCooldownSteps &&
                        player.NextJumpTick - ArenaRules.JumpCooldownSteps <= tick)) &&
                    (player.Lives == 0 ? player.BodyId == 0 && player.StickX == 0 && player.StickZ == 0 : player.BodyId > 0),
                    "InvalidState", "$.state.players");
                players.Add(player);
            }
            JsonData.Require(players.Select(p => p.Seat).SequenceEqual(seats), "InvalidState", "$.state.players");
            return players.AsReadOnly();
        }

        private static PhysicsSnapshot ReadPhysics(JsonElement physics, string backend)
        {
            ProtocolJson.Object(physics, "$.state.physics", "backend", "data", "hash", "workerThreads");
            JsonData.Require(ProtocolJson.String(physics.GetProperty("backend"), "$.physics.backend") == backend, "PhysicsBackendMismatch", "$.state.physics.backend");
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(ProtocolJson.String(physics.GetProperty("data"), "$.physics.data"));
            }
            catch (FormatException error) { throw new ProtocolException("InvalidState", error.Message, "$.state.physics.data", error); }
            JsonData.Require(JsonData.Hash(bytes) == ProtocolJson.Hash(physics.GetProperty("hash"), "$.physics.hash"), "PhysicsHashMismatch", "$.state.physics.hash");
            return new PhysicsSnapshot(backend, bytes, Integer(physics, "workerThreads"));
        }

        private static IReadOnlyList<BodyState> ReadPhysicalBodies(JsonElement value)
        {
            JsonData.Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= 1024, "InvalidState", "$.state.bodies");
            var bodies = new List<BodyState>();
            foreach (JsonElement body in ProtocolJson.Array(value, "$.state.bodies"))
            {
                ProtocolJson.Object(body, "$.body", "id", "position", "rotation", "velocity", "angularVelocity", "active", "dynamic");
                bodies.Add(new BodyState(ProtocolJson.UInt64(body.GetProperty("id"), "$.body.id"), Vector(body.GetProperty("position")),
                    Rotation(body.GetProperty("rotation")), Vector(body.GetProperty("velocity")), Vector(body.GetProperty("angularVelocity")),
                    Boolean(body.GetProperty("active")), Boolean(body.GetProperty("dynamic"))));
            }
            return bodies.AsReadOnly();
        }

        private static (IReadOnlyList<ulong> Removed, IReadOnlyList<BodyDefinition> Added) ReadPendingChanges(
            JsonElement value, IReadOnlyList<BodyState> bodies, IReadOnlyList<ArenaPlayer> players, int neutralLimit, ulong nextId)
        {
            var visible = new HashSet<ulong>();
            ulong previous = 0;
            foreach (var body in bodies)
            {
                JsonData.Require(body.Id > previous && body.Id < nextId && body.Dynamic == (body.Id > ArenaRules.SceneryBodies),
                    "InvalidState", "$.state.bodies");
                visible.Add(body.Id);
                previous = body.Id;
            }
            JsonData.Require(Enumerable.Range(1, ArenaRules.SceneryBodies).All(id => visible.Contains((ulong)id)),
                "InvalidState", "$.state.bodies");
            var removed = new List<ulong>();
            foreach (var item in ProtocolJson.Array(value.GetProperty("removed"), "$.state.removed"))
            {
                ulong id = ProtocolJson.UInt64(item, "$.state.removed[]");
                JsonData.Require(id > ArenaRules.SceneryBodies && visible.Remove(id), "InvalidState", "$.state.removed");
                removed.Add(id);
            }
            var added = new List<BodyDefinition>();
            foreach (var item in ProtocolJson.Array(value.GetProperty("added"), "$.state.added"))
            {
                ProtocolJson.Object(item, "$.body", "id", "shape", "position");
                ulong id = Unsigned(item, "id");
                JsonData.Require(id > previous && id < nextId, "InvalidState", "$.state.added");
                previous = id;
                var shape = Shape(item.GetProperty("shape"));
                var position = Vector(item.GetProperty("position"));
                bool player = players.Any(p => p.BodyId == id);
                JsonData.Require(!player || shape == ShapeKind.Sphere, "InvalidState", "$.state.added");
                var body = player ? ArenaSimulation.PlayerBall(id, position) : ArenaSimulation.NeutralBody(id, shape, position);
                visible.Add(id);
                added.Add(body);
            }
            var livingIds = players.Where(p => p.Lives > 0).Select(p => p.BodyId).ToArray();
            JsonData.Require(livingIds.Distinct().Count() == livingIds.Length &&
                livingIds.All(id => id > ArenaRules.SceneryBodies && visible.Contains(id)) &&
                visible.Count - livingIds.Length - ArenaRules.SceneryBodies <= neutralLimit, "InvalidState", "$.state.players");
            return (removed.AsReadOnly(), added.AsReadOnly());
        }

        internal static void WriteState(Utf8JsonWriter writer, ArenaCheckpoint state)
        {
            var bodies = state.PhysicalBodies ?? throw new ArgumentException("缺少文件快照的物理诊断数据。");
            byte[] bytes = state.Physics.GetData();
            writer.WriteStartObject();
            WriteTicks(writer, state.Tick, state.OutcomeTick);
            writer.WriteString("randomState", Text(state.RandomState));
            writer.WriteNumber("forfeits", state.Forfeits);
            WritePlayers(writer, state.Players);
            writer.WriteStartArray("removed");
            foreach (ulong id in state.Removed)
            { writer.WriteStringValue(Text(id)); }
            writer.WriteEndArray();
            writer.WriteStartArray("added");
            foreach (var body in state.Added)
            {
                writer.WriteStartObject();
                writer.WriteString("id", Text(body.Id));
                writer.WriteString("shape", body.Shape.ToString());
                writer.WritePropertyName("position");
                WriteVector(writer, body.Position);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteString("nextId", Text(state.NextId));
            writer.WriteStartObject("physics");
            writer.WriteString("backend", state.Physics.Backend);
            writer.WriteNumber("workerThreads", state.Physics.WorkerThreads);
            writer.WriteBase64String("data", bytes);
            writer.WriteString("hash", JsonData.Hash(bytes));
            writer.WriteEndObject();
            writer.WritePropertyName("bodies");
            WriteBodies(writer, bodies);
            writer.WriteEndObject();
        }

        private static void WriteBodies(Utf8JsonWriter writer, IReadOnlyList<BodyState> bodies)
        {
            writer.WriteStartArray();
            foreach (BodyState body in bodies)
            {
                writer.WriteStartObject();
                WriteBodyFields(writer, body);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        internal static void WriteObservation(Utf8JsonWriter writer, ArenaView view)
        {
            writer.WriteStartObject();
            WriteTicks(writer, view.Tick, view.OutcomeTick);
            writer.WriteNumber("winnerSeat", view.WinnerSeat);
            WritePlayers(writer, view.Players);
            writer.WritePropertyName("bodies");
            WriteObservedBodies(writer, view.Bodies);
            writer.WriteEndObject();
        }

        private static void WriteTicks(Utf8JsonWriter writer, long tick, long? outcomeTick)
        {
            writer.WriteString("tick", StateCodec.Text(tick));
            if (outcomeTick.HasValue)
            { writer.WriteString("outcomeTick", StateCodec.Text(outcomeTick.Value)); }
            else
            { writer.WriteNull("outcomeTick"); }
        }

        private static void WritePlayers(Utf8JsonWriter writer, IReadOnlyList<ArenaPlayer> players)
        {
            writer.WriteStartArray("players");
            foreach (var player in players)
            {
                writer.WriteStartObject();
                writer.WriteNumber("seat", player.Seat);
                writer.WriteNumber("lives", player.Lives);
                writer.WriteString("bodyId", Text(player.BodyId));
                writer.WriteNumber("stickX", player.StickX);
                writer.WriteNumber("stickZ", player.StickZ);
                writer.WriteString("nextJumpTick", StateCodec.Text(player.NextJumpTick));
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        private static void WriteObservedBodies(Utf8JsonWriter writer, IReadOnlyList<ObservedBody> bodies)
        {
            writer.WriteStartArray();
            foreach (ObservedBody body in bodies)
            {
                writer.WriteStartObject();
                WriteBodyFields(writer, body);
                writer.WriteString("shape", body.Shape.ToString());
                writer.WritePropertyName("size");
                WriteVector(writer, body.Size);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        private static void WriteBodyFields(Utf8JsonWriter writer, BodyState body)
        {
            writer.WriteString("id", Text(body.Id));
            writer.WritePropertyName("position");
            WriteVector(writer, body.Position);
            writer.WritePropertyName("rotation");
            WriteRotation(writer, body.Rotation);
            writer.WritePropertyName("velocity");
            WriteVector(writer, body.Velocity);
            writer.WritePropertyName("angularVelocity");
            WriteVector(writer, body.AngularVelocity);
            writer.WriteBoolean("active", body.Active);
            writer.WriteBoolean("dynamic", body.Dynamic);
        }

        internal static void WriteEvent(Utf8JsonWriter writer, GameEvent value)
        {
            writer.WriteStartObject();
            if (value is ArenaContact contact)
            {
                writer.WriteString("type", contact.Contact.Started ? "ContactStarted" : "ContactEnded");
                writer.WriteString("first", Text(contact.Contact.First));
                writer.WriteString("second", Text(contact.Contact.Second));
                writer.WriteString("firstShape", Text(contact.Contact.FirstShape));
                writer.WriteString("secondShape", Text(contact.Contact.SecondShape));
            }
            else
            {
                throw new ArgumentException("未知事件。");
            }
            writer.WriteEndObject();
        }

        internal static void ValidateResult(JsonElement result)
        {
            string[] errors = { "UnknownSeat", "PlayerEliminated", "MatchFinished" };
            foreach (JsonElement input in result.GetProperty("inputs").EnumerateArray())
            {
                if (!input.GetProperty("accepted").GetBoolean())
                {
                    JsonData.Require(Array.IndexOf(errors, input.GetProperty("error").GetString()) >= 0, "InvalidReplay", "$.error");
                }
            }
            foreach (JsonElement item in ProtocolJson.Array(result.GetProperty("events"), "$.events"))
            {
                JsonData.Require(item.ValueKind == JsonValueKind.Object && item.TryGetProperty("type", out _), "InvalidReplay", "$.events");
                string type = ProtocolJson.String(item.GetProperty("type"), "$.event.type");
                JsonData.Require(type == "ContactStarted" || type == "ContactEnded", "InvalidReplay", "$.event.type");
                ProtocolJson.Object(item, "$.event", "type", "first", "second", "firstShape", "secondShape");
                ulong first = Unsigned(item, "first"), second = Unsigned(item, "second");
                JsonData.Require(first > 0 && first < second && Unsigned(item, "firstShape") <= uint.MaxValue &&
                    Unsigned(item, "secondShape") <= uint.MaxValue, "InvalidReplay", "$.contact");
            }
        }

        internal static int Integer(JsonElement value, string field) => ProtocolJson.Int32(value.GetProperty(field), "$." + field);
        private static long Long(JsonElement value, string field) => ProtocolJson.Int64(value.GetProperty(field), "$." + field);
        private static ulong Unsigned(JsonElement value, string field) => ProtocolJson.UInt64(value.GetProperty(field), "$." + field);

        private static ShapeKind Shape(JsonElement value)
        {
            string name = ProtocolJson.String(value, "$.shape");
            JsonData.Require(name == "Sphere" || name == "Box", "InvalidProtocol", "$.shape");
            return name == "Sphere" ? ShapeKind.Sphere : ShapeKind.Box;
        }
        private static float Number(JsonElement value)
        {
            JsonData.Require(value.ValueKind == JsonValueKind.Number, "InvalidProtocol", "$.number");
            float number = PhysicsJsonFloat.Read(value);
            JsonData.Require(BodyDefinition.Finite(number), "InvalidProtocol", "$.number");
            return number;
        }
        private static bool Boolean(JsonElement value)
        {
            JsonData.Require(value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False, "InvalidProtocol", "$.boolean");
            return value.GetBoolean();
        }
        private static Vector3 Vector(JsonElement value)
        {
            JsonData.Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 3, "InvalidProtocol", "$.vector");
            return new Vector3(Number(value[0]), Number(value[1]), Number(value[2]));
        }
        private static Quaternion Rotation(JsonElement value)
        {
            JsonData.Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 4, "InvalidProtocol", "$.rotation");
            var rotation = new Quaternion(Number(value[0]), Number(value[1]), Number(value[2]), Number(value[3]));
            JsonData.Require(Math.Abs(rotation.LengthSquared() - 1) <= 0.00001f, "InvalidProtocol", "$.rotation");
            return rotation;
        }
        private static void WriteVector(Utf8JsonWriter writer, Vector3 value)
        {
            writer.WriteStartArray();
            PhysicsJsonFloat.Write(writer, value.X);
            PhysicsJsonFloat.Write(writer, value.Y);
            PhysicsJsonFloat.Write(writer, value.Z);
            writer.WriteEndArray();
        }
        private static void WriteRotation(Utf8JsonWriter writer, Quaternion value)
        {
            writer.WriteStartArray();
            PhysicsJsonFloat.Write(writer, value.X);
            PhysicsJsonFloat.Write(writer, value.Y);
            PhysicsJsonFloat.Write(writer, value.Z);
            PhysicsJsonFloat.Write(writer, value.W);
            writer.WriteEndArray();
        }
        private static string Text(ulong value) => value.ToString(CultureInfo.InvariantCulture);
    }
}
