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
        private readonly JsonElement _configuration;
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
                return new { sequence = StateCodec.Text(_game.Submit(command)) };
            }
            ProtocolJson.Object(request, "$", "op");
            switch (op)
            {
                case "describe":
                    return new { game = _module.Description, configuration = _configuration, actions = _game is IGameActions };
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
                    var next = StateCodec.Restore(StateCodec.Read(_saved.Value, _registry), _environment);
                    var previous = _game;
                    _game = next;
                    previous.Dispose();
                    return _game.Observe();
                case "exit":
                    return JsonData.EmptyObject;
                default:
                    throw new ProtocolException("UnknownOperation", "Unknown operation.", "$.op");
            }
        }

        private void RequireEmptyQueue() => JsonData.Require(_game.Pending == 0, "PendingCommands", "$.runtime.pending");
        public void Dispose() => _game.Dispose();
    }
}
