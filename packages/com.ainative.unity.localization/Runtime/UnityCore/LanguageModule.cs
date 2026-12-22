#nullable enable
using System;
using System.Threading;
using AiNative.Unity.Localization;
using AiNative.UnityCore.Exceptions;
using AiNative.UnityCore.Interfaces;
using Cysharp.Threading.Tasks;

namespace AiNative.UnityCore.Localization
{
    public interface IGameLanguage
    {
        GameLanguage Current { get; }
    }

    /// <summary>可选应用级托管。每轮创建新的语言实例，游戏提供当前档案及启动词表。</summary>
    public sealed class LanguageModule : IModule, IGameLanguage
    {
        private readonly Func<GameLanguage> _create;
        private GameLanguage? _current;

        public LanguageModule(Func<GameLanguage> create)
        {
            _create = create ?? throw new ArgumentNullException(nameof(create));
        }

        public GameLanguage Current => _current ?? throw new InvalidOperationException("Language is not initialized.");
        public string GetModuleName() => "AiNative.UnityCore.Localization";
        public void OnRegister(ICore core) => core.RegisterInterface<IGameLanguage, LanguageModule>(this);

        public UniTask<UniCoreException?> Initialize(ICore core, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _current = _create() ?? throw new InvalidOperationException("Language factory returned no instance.");
            return UniTask.FromResult<UniCoreException?>(null);
        }

        public void AfterInitialize(ICore core) { }
        public UniTask<UniCoreException?> Start(ICore core, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return UniTask.FromResult<UniCoreException?>(null);
        }

        public void AfterStart(ICore core) { }
        public void Shut(ICore core)
        {
            var language = _current;
            _current = null;
            language?.Dispose();
        }
    }
}
