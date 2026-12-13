using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace AiNative.Hosting
{
    /// <summary>由游戏明确开放一个可在步间替换的顶层整数。没有声明的游戏不能试调。</summary>
    public interface ITrialField
    {
        string TrialField { get; }
    }

    /// <summary>单机调试宿主借用当前实例。一个实验允许从同一个检查点多次派生，存档槽由调用方管理。</summary>
    public sealed class MatchTrials
    {
        private readonly GameRegistry _registry;
        private readonly IGameModule _module;
        private readonly HostEnvironment _environment;
        private readonly string _observation;
        private readonly List<Segment> _completed = new List<Segment>();
        private readonly List<CommandOperation> _operations = new List<CommandOperation>();
        private IHostedGame _game;
        private SnapshotData _start;
        private string _kind = "baseline";
        private JsonElement _previous;

        public MatchTrials(IGameModule module, JsonElement configuration, IHostedGame game, HostEnvironment environment)
        {
            Field = (module as ITrialField)?.TrialField ??
                throw new ProtocolException("TrialsUnavailable", "游戏未声明可试调字段。", "$.gameId");
            _module = module;
            _registry = new GameRegistry(module);
            _environment = environment;
            _game = game;
            Original = StateCodec.Read(StateCodec.Encode(module, configuration, game, environment), _registry);
            _observation = JsonData.Hash(game.Observe());
            _start = Original;
            _previous = Original.Configuration;
        }

        public SnapshotData Original { get; }
        public string Field { get; }
        public string ConfigHash => _start.Json.GetProperty("configHash").GetString()!;
        public long Tick => _game.Tick;
        public int Value => _start.Configuration.GetProperty(Field).GetInt32();

        // 实时对局只保留操作。导出时在独立实例重演、核对每段终点并生成标准 v2 回放。
        public void Submitted(JsonElement command) => _operations.Add(new CommandOperation(command));
        public void Advanced() => _operations.Add(new CommandOperation(null));

        public JsonElement WithValue(int value) =>
            JsonData.WithProperty(Original.Configuration, Field, JsonData.Write(w => w.WriteNumberValue(value)));

        public JsonElement Validate(JsonElement requested)
        {
            var configuration = _module.ReadConfiguration(requested);
            var allowed = WithValue(configuration.GetProperty(Field).GetInt32());
            JsonData.Require(JsonData.Hash(allowed) == JsonData.Hash(configuration), "RestartRequired", "$.configuration");
            return configuration;
        }

        /// <summary>publish 接收已核验的独立实例并负责接管或释放它。传入 null 配置表示回到完整原检查点。</summary>
        public void Switch(long tick, string configHash, JsonElement? requested, Action<IHostedGame, JsonElement> publish)
        {
            JsonData.Require(_game.Pending == 0, "PendingCommands", "$.runtime.pending");
            JsonData.Require(tick == Tick && configHash == ConfigHash, "StaleTrial", "$.tick");
            Segment closing = CaptureSegment();
            SnapshotData start = Original;
            string observation = _observation;
            if (requested.HasValue)
            {
                JsonData.Require(closing.FinalHash == Original.Json.GetProperty("stateHash").GetString(),
                    "RevertRequired", "$.stateHash");
                var configuration = Validate(requested.Value);
                // 用新配置校验旧状态，再从候选实例重新编码，绝不改写原快照的任何字段或摘要。
                using var candidate = _module.Restore(configuration, Original.State, Original.Runtime);
                start = StateCodec.Read(StateCodec.Encode(_module, configuration, candidate, _environment), _registry);
                RequireSamePosition(Original, start);
                observation = JsonData.Hash(candidate.Observe());
            }
            var next = StateCodec.Restore(start, _environment);
            try
            {
                JsonData.Require(observation == JsonData.Hash(next.Observe()), "RestoreObservationMismatch", "$.observation");
            }
            catch { next.Dispose(); throw; }
            publish(next, start.Configuration);
            _completed.Add(closing);
            _previous = _start.Configuration;
            _start = start;
            _game = next;
            _kind = requested.HasValue ? "trial" : "return";
            _operations.Clear();
        }

        private static void RequireSamePosition(SnapshotData original, SnapshotData next)
        {
            JsonData.Require(JsonData.Hash(original.State) == JsonData.Hash(next.State) &&
                JsonData.Hash(original.Json.GetProperty("runtime")) == JsonData.Hash(next.Json.GetProperty("runtime")),
                "TrialStateMismatch", "$.state");
        }

        private sealed class Segment
        {
            public Segment(string kind, JsonElement previous, SnapshotData start, CommandFile commands, string finalHash)
            {
                Kind = kind;
                Previous = previous;
                Start = start;
                Commands = commands;
                FinalHash = finalHash;
            }

            public string Kind { get; }
            public JsonElement Previous { get; }
            public SnapshotData Start { get; }
            public CommandFile Commands { get; }
            public string FinalHash { get; }
        }

        private Segment CaptureSegment()
        {
            var final = StateCodec.Encode(_module, _start.Configuration, _game, _environment);
            var commands = CommandFile.Read(CommandFile.Encode(_operations), _module);
            return new Segment(_kind, _previous, _start, commands, final.GetProperty("stateHash").GetString()!);
        }

        public static void Verify(JsonElement record, IGameModule module, HostEnvironment environment)
        {
            ProtocolJson.Object(record, "$", "trialVersion", "checkpoint", "segments");
            JsonData.Require(ProtocolJson.Int32(record.GetProperty("trialVersion"), "$.trialVersion") == 1,
                "UnsupportedVersion", "$.trialVersion");
            var registry = new GameRegistry(module);
            var origin = StateCodec.Read(record.GetProperty("checkpoint"), registry);
            origin.Environment.RequireMatch(environment);
            string field = (module as ITrialField)?.TrialField ??
                throw new ProtocolException("TrialsUnavailable", "游戏未声明可试调字段。", "$.gameId");
            var previous = origin.Configuration;
            string originalHash = JsonData.Hash(previous);
            string lastState = origin.Json.GetProperty("stateHash").GetString()!;
            int index = 0;
            foreach (var segment in ProtocolJson.Array(record.GetProperty("segments"), "$.segments"))
            {
                string path = "$.segments[" + index + "]";
                ProtocolJson.Object(segment, path, "kind", "tick", "field", "before", "after", "beforeHash", "afterHash",
                    "finalStateHash", "replay");
                var replay = ReplayRecord.Read(segment.GetProperty("replay"), registry);
                var start = replay.Initial;
                RequireSamePosition(origin, start);
                string kind = ProtocolJson.String(segment.GetProperty("kind"), path + ".kind");
                var current = start.Configuration;
                string hash = JsonData.Hash(current);
                JsonData.Require(index == 0 ? kind == "baseline" : kind == "return" || kind == "trial",
                    "InvalidTrial", path + ".kind");
                if (kind == "trial")
                {
                    var allowed = JsonData.WithProperty(origin.Configuration, field, current.GetProperty(field));
                    JsonData.Require(lastState == origin.Json.GetProperty("stateHash").GetString() &&
                        JsonData.Hash(allowed) == hash, "InvalidTrial", path);
                }
                else
                { JsonData.Require(hash == originalHash, "InvalidTrial", path); }
                JsonData.Require(ProtocolJson.Int64(segment.GetProperty("tick"), path + ".tick") == start.Runtime.Tick &&
                    ProtocolJson.String(segment.GetProperty("field"), path + ".field") == field &&
                    ProtocolJson.Int32(segment.GetProperty("before"), path + ".before") == previous.GetProperty(field).GetInt32() &&
                    ProtocolJson.Int32(segment.GetProperty("after"), path + ".after") == current.GetProperty(field).GetInt32() &&
                    ProtocolJson.Hash(segment.GetProperty("beforeHash"), path + ".beforeHash") == JsonData.Hash(previous) &&
                    ProtocolJson.Hash(segment.GetProperty("afterHash"), path + ".afterHash") == hash, "InvalidTrial", path);
                using var game = StateCodec.Restore(start, environment);
                try
                {
                    var result = HostVerification.Record(module, current, game, replay.Commands, environment, replay);
                    lastState = result.Snapshot.GetProperty("stateHash").GetString()!;
                    JsonData.Require(lastState == ProtocolJson.Hash(segment.GetProperty("finalStateHash"), path + ".finalStateHash"),
                        "TrialReplayMismatch", path);
                }
                catch (ReplayMismatchException error)
                {
                    throw new ProtocolException("TrialReplayMismatch", error.Message, path, error);
                }
                previous = current;
                index++;
            }
            JsonData.Require(index > 0, "InvalidTrial", "$.segments");
        }

        public JsonElement Export()
        {
            var last = CaptureSegment();
            return JsonData.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteNumber("trialVersion", 1);
                writer.WritePropertyName("checkpoint");
                Original.Json.WriteTo(writer);
                writer.WriteStartArray("segments");
                foreach (Segment segment in _completed.Append(last))
                {
                    using var game = StateCodec.Restore(segment.Start, _environment);
                    var run = HostVerification.Record(_module, segment.Start.Configuration, game, segment.Commands, _environment);
                    JsonData.Require(run.Snapshot.GetProperty("stateHash").GetString() == segment.FinalHash,
                        "TrialReplayMismatch", "$.segments");
                    writer.WriteStartObject();
                    writer.WriteString("kind", segment.Kind);
                    writer.WriteString("tick", StateCodec.Text(segment.Start.Runtime.Tick));
                    writer.WriteString("field", Field);
                    writer.WriteNumber("before", segment.Previous.GetProperty(Field).GetInt32());
                    writer.WriteNumber("after", segment.Start.Configuration.GetProperty(Field).GetInt32());
                    writer.WriteString("beforeHash", JsonData.Hash(segment.Previous));
                    writer.WriteString("afterHash", JsonData.Hash(segment.Start.Configuration));
                    writer.WriteString("finalStateHash", segment.FinalHash);
                    writer.WritePropertyName("replay");
                    run.Replay.WriteTo(writer);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            });
        }
    }
}
