using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace AiNative.Hosting
{
    /// <summary>在宿主完成操作后立即取证，不推进借用的会话。每个记录器只服务一个连续操作区间。</summary>
    public sealed class HostTraceRecorder
    {
        private readonly IGameModule _module;
        private readonly JsonElement _configuration;
        private readonly IHostedGame _game;
        private readonly HostEnvironment _environment;
        private readonly bool _retainReplay;
        private readonly string _configHash;
        private readonly List<CommandOperation> _operations = new List<CommandOperation>();
        private readonly List<JsonElement> _checkpoints = new List<JsonElement>();

        public HostTraceRecorder(IGameModule module, JsonElement configuration, IHostedGame game, HostEnvironment environment)
            : this(module, configuration, game, environment, retainReplay: true) { }

        /// <summary>关闭回放留存时只持有初始及最近检查点，仍逐项验证，结束时使用 FinishSnapshot。</summary>
        public HostTraceRecorder(IGameModule module, JsonElement configuration, IHostedGame game,
            HostEnvironment environment, bool retainReplay)
        {
            _retainReplay = retainReplay;
            _module = module;
            _configuration = configuration;
            _game = game;
            _environment = environment;
            InitialSnapshot = StateCodec.Encode(module, configuration, game, environment);
            _configHash = InitialSnapshot.GetProperty("configHash").GetString()!;
            InitialCheckpoint = Capture(null, JsonData.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("kind", "initial");
                writer.WriteEndObject();
            }));
            LastCheckpoint = InitialCheckpoint;
        }

        public JsonElement InitialSnapshot { get; }
        public JsonElement InitialCheckpoint { get; }
        public int Count { get; private set; }
        public int Accepted { get; private set; }
        public int Rejected { get; private set; }

        public JsonElement Submitted(JsonElement command, long sequence)
        {
            JsonElement result = JsonData.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("kind", "submitted");
                writer.WriteString("sequence", StateCodec.Text(sequence));
                writer.WriteEndObject();
            });
            return Append(new CommandOperation(_module.ReadCommand(command)), result);
        }

        public JsonElement Advanced(JsonElement result)
        {
            JsonElement checkpoint = Append(new CommandOperation(null), result);
            foreach (JsonElement input in result.GetProperty("inputs").EnumerateArray())
            {
                if (input.GetProperty("accepted").GetBoolean())
                {
                    Accepted++;
                }
                else
                {
                    Rejected++;
                }
            }
            return checkpoint;
        }

        private JsonElement Append(CommandOperation operation, JsonElement result)
        {
            JsonElement checkpoint = Capture(Count, result);
            ReplayRecord.ValidateTransition(LastCheckpoint, checkpoint, operation, _module);
            if (_retainReplay)
            {
                _operations.Add(operation);
                _checkpoints.Add(checkpoint);
            }
            Count++;
            LastCheckpoint = checkpoint;
            return checkpoint;
        }

        /// <summary>核对对局未发生未记录的变更，并导出可恢复的 v2 快照。</summary>
        public JsonElement FinishSnapshot()
        {
            JsonElement snapshot = StateCodec.Encode(_module, _configuration, _game, _environment);
            JsonElement last = LastCheckpoint;
            JsonData.Require(snapshot.GetProperty("stateHash").GetString() == last.GetProperty("stateHash").GetString(),
                "UnrecordedOperation", "$.runtime");
            return snapshot;
        }

        public RecordedRun Finish()
        {
            JsonElement snapshot = FinishSnapshot();
            return new RecordedRun(EncodeReplay(Count), snapshot, _game.Observe(), Accepted, Rejected);
        }

        /// <summary>最后一个通过相邻操作校验的检查点，含尚未推进的提交。</summary>
        public JsonElement LastCheckpoint { get; private set; }

        /// <summary>导出到最后一次已记录推进的可回放前缀。故障后不访问会话，未推进的提交保留在 LastCheckpoint。</summary>
        public JsonElement CaptureReplayPrefix()
        {
            int length = _operations.FindLastIndex(operation => !operation.Command.HasValue) + 1;
            return EncodeReplay(length);
        }

        private JsonElement EncodeReplay(int length)
        {
            if (!_retainReplay)
            {
                throw new InvalidOperationException("未启用完整回放留存。");
            }
            JsonElement commands = CommandFile.Encode(_operations.Take(length));
            return JsonData.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteNumber("formatVersion", 2);
                writer.WritePropertyName("initialSnapshot");
                InitialSnapshot.WriteTo(writer);
                writer.WritePropertyName("commands");
                commands.WriteTo(writer);
                writer.WritePropertyName("initialCheckpoint");
                InitialCheckpoint.WriteTo(writer);
                writer.WriteStartArray("checkpoints");
                foreach (JsonElement checkpoint in _checkpoints.Take(length))
                {
                    checkpoint.WriteTo(writer);
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            });
        }

        private JsonElement Capture(int? index, JsonElement result)
        {
            JsonElement runtime = StateCodec.Runtime(_game), state = _game.CaptureGameState();
            return JsonData.Write(writer =>
            {
                writer.WriteStartObject();
                if (index.HasValue)
                {
                    writer.WriteNumber("operationIndex", index.Value);
                }
                else
                {
                    writer.WriteNull("operationIndex");
                }
                writer.WritePropertyName("runtime");
                runtime.WriteTo(writer);
                writer.WritePropertyName("state");
                state.WriteTo(writer);
                writer.WriteString("stateHash", StateCodec.Digest(_module, _configHash, runtime, state));
                writer.WritePropertyName("result");
                result.WriteTo(writer);
                writer.WriteEndObject();
            });
        }
    }
}
