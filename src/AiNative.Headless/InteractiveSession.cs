using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AiNative.Hosting;

namespace AiNative.Headless
{
    /// <summary>输入输出由 CLI 持有。单行单请求，动作结算和快照仍由已注册的游戏与 v2 编解码器负责。</summary>
    internal sealed class InteractiveSession : IDisposable
    {
        private readonly GameRegistry _registry;
        private readonly IGameModule _module;
        private JsonElement _configuration;
        private MatchTrials? _trials;
        private readonly HostEnvironment _environment;
        private IHostedGame _game;
        private JsonElement? _saved;

        public InteractiveSession(GameRegistry registry, IGameModule module, JsonElement configuration,
            HostEnvironment environment, ulong seed, SnapshotData? initial)
        {
            _registry = registry;
            _module = module;
            _configuration = configuration;
            _environment = environment;
            _saved = initial?.Json;
            _game = initial == null ? module.Create(configuration, seed) : StateCodec.Restore(initial, environment);
        }

        public void Process(TextReader input, TextWriter output)
        {
            while (input.ReadLine() is string line)
            {
                string? op = null;
                try
                {
                    var request = JsonData.Parse(Encoding.UTF8.GetBytes(line));
                    if (request.ValueKind != JsonValueKind.Object || !request.TryGetProperty("op", out var value))
                    {
                        throw new ProtocolException("InvalidRequest", "Expected an operation.", "$.op");
                    }
                    op = ProtocolJson.String(value, "$.op");
                    object data = Execute(op, request);
                    output.WriteLine(JsonSerializer.Serialize(new
                    {
                        ok = true,
                        op,
                        tick = StateCodec.Text(_game.Tick),
                        pending = _game.Pending,
                        data
                    }));
                }
                catch (ProtocolException failure)
                {
                    output.WriteLine(JsonSerializer.Serialize(new { ok = false, code = failure.Code, path = failure.Path }));
                    op = null;
                }
                output.Flush();
                if (op == "exit")
                {
                    return;
                }
            }
        }

        private object Execute(string op, JsonElement request)
        {
            if (op == "submit")
            {
                ProtocolJson.Object(request, "$", "op", "command");
                var command = _module.ReadCommand(request.GetProperty("command"));
                long sequence = _game.Submit(command);
                _trials?.Submitted(command);
                return new { sequence = StateCodec.Text(sequence) };
            }
            if (op == "verifyTrials")
            {
                ProtocolJson.Object(request, "$", "op", "record");
                MatchTrials.Verify(request.GetProperty("record"), _module, _environment);
                return new { matched = true };
            }
            if (op == "tune" || op == "revert")
            {
                RequireEmptyQueue();
                var trials = Trials;
                JsonElement? configuration = null;
                if (op == "tune")
                {
                    ProtocolJson.Object(request, "$", "op", "tick", "configHash", "field", "value");
                    JsonData.Require(ProtocolJson.String(request.GetProperty("field"), "$.field") == trials.Field,
                        "RestartRequired", "$.field");
                    configuration = trials.WithValue(ProtocolJson.Int32(request.GetProperty("value"), "$.value"));
                }
                else
                {
                    ProtocolJson.Object(request, "$", "op", "tick", "configHash");
                }
                trials.Switch(ProtocolJson.Int64(request.GetProperty("tick"), "$.tick"),
                    ProtocolJson.Hash(request.GetProperty("configHash"), "$.configHash"), configuration, Replace);
                return new { configHash = trials.ConfigHash, configuration = _configuration, observation = _game.Observe() };
            }
            ProtocolJson.Object(request, "$", "op");
            switch (op)
            {
                case "describe":
                    return new { game = _module.Description, configuration = _configuration, actions = _game is IGameActions };
                case "checkpoint":
                    RequireEmptyQueue();
                    JsonData.Require(_trials == null, "TrialInProgress", "$.op");
                    _trials = new MatchTrials(_module, _configuration, _game, _environment);
                    return new { field = _trials.Field, snapshot = _trials.Original.Json };
                case "trials":
                    return Trials.Export();
                case "endTrials":
                    RequireEmptyQueue();
                    _trials = null;
                    return JsonData.EmptyObject;
                case "observe":
                    return _game.Observe();
                case "actions":
                    RequireEmptyQueue();
                    if (_game is not IGameActions actions)
                    {
                        throw new ProtocolException("ActionsUnavailable", "This game has no action provider.", "$.op");
                    }
                    return new { exhaustive = actions.Exhaustive, commands = actions.AvailableActions().ToArray() };
                case "advance":
                    var result = _game.Advance();
                    _trials?.Advanced();
                    return new { result, observation = _game.Observe() };
                case "save":
                    RequireEmptyQueue();
                    _saved = StateCodec.Encode(_module, _configuration, _game, _environment);
                    return _saved.Value;
                case "restore":
                    RequireEmptyQueue();
                    if (!_saved.HasValue)
                    {
                        throw new ProtocolException("NoSnapshot", "Save before restoring.", "$.op");
                    }
                    var snapshot = StateCodec.Read(_saved.Value, _registry);
                    Replace(StateCodec.Restore(snapshot, _environment), snapshot.Configuration);
                    _trials = null;
                    return _game.Observe();
                case "exit":
                    return JsonData.EmptyObject;
                default:
                    throw new ProtocolException("UnknownOperation", "Unknown operation.", "$.op");
            }
        }

        private MatchTrials Trials => _trials ??
            throw new ProtocolException("NoCheckpoint", "请先建立试调检查点。", "$.op");

        private void Replace(IHostedGame game, JsonElement configuration)
        {
            var previous = _game;
            _game = game;
            _configuration = configuration;
            previous.Dispose();
        }

        private void RequireEmptyQueue() => JsonData.Require(_game.Pending == 0, "PendingCommands", "$.runtime.pending");
        public void Dispose() => _game.Dispose();
    }
}
