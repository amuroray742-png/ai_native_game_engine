#if UNITY_EDITOR
#nullable enable
using System;
using System.Text.Json;
using AiNative.Hosting;

namespace AiNative.Unity
{
    public interface ITrialTarget
    {
        TrialControls? TrialControls { get; }
    }

    /// <summary>每个编辑器单机对局独占。显式建立检查点后才记录，正式 Player 不编译调试入口。</summary>
    public sealed class TrialControls
    {
        private readonly IGameModule _module;
        private readonly Func<HostEnvironment> _identity;
        private readonly Action<IHostedGame, JsonElement> _publish;
        private readonly Action? _requireIdle;
        private IHostedGame _game;
        private JsonElement _configuration;
        private bool _experimental;
        private bool _experimentalCheckpoint;

        // End 只结束记录。再次 Begin 也不能把实验局的检查点升级为正式进度。
        public bool CanSaveProgress => Active == null && !_experimental;

        public TrialControls(IGameModule module, IHostedGame game, JsonElement configuration, Func<HostEnvironment> identity,
            Action<IHostedGame, JsonElement> publish, Action? requireIdle = null)
        {
            _module = module;
            _game = game;
            _configuration = configuration;
            _identity = identity;
            _publish = publish;
            _requireIdle = requireIdle;
        }

        public event Action? Switched;
        public MatchTrials? Active { get; private set; }
        public Func<JsonElement>? NextConfiguration { get; set; }

        public MatchTrials Begin()
        {
            _requireIdle?.Invoke();
            if (Active != null) { throw new InvalidOperationException("请先结束当前试调。"); }
            _experimentalCheckpoint = _experimental;
            return Active = new MatchTrials(_module, _configuration, _game, _identity());
        }

        public void Switch(long tick, string hash, JsonElement? proposed)
        {
            _requireIdle?.Invoke();
            var trials = Active ?? throw new InvalidOperationException("请先建立检查点。");
            trials.Switch(tick, hash, proposed, (game, config) =>
            {
                _publish(game, config);
                _experimental = proposed.HasValue || _experimentalCheckpoint;
                _configuration = config;
                _game = game;
            });
            Switched?.Invoke();
        }

        public void Verify(JsonElement record) => MatchTrials.Verify(record, _module, _identity());

        public void End() => Active = null;
    }
}
#endif
