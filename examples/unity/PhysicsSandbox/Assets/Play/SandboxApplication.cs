#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using AiNative.UnityCore.Assets;
using AiNative.UnityCore.Localization.Assets;
using AiNative.UnityCore.Input.UI;
using AiNative.Unity.Localization;
using AiNative.UnityCore.UI;
using AiNative.UnityCore.Network;
using AiNative.Multiplayer.Protocol.Serialization;
using UnityEngine.UI;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.EventSystems;
using AppCore = AiNative.UnityCore.Core;

namespace AiNative.Examples.PhysicsPlay
{
    internal enum SandboxLoadState { Detached, Initializing, LoadingAssets, Ready, Failed, Closing }

    public sealed class SandboxApplication : MonoBehaviour
    {
#if AINATIVE_ACCEPTANCE
        private const string PreferenceId = "PhysicsSandbox.Acceptance";
        private const string SaveDirectory = "physics-sandbox-acceptance";
#else
        private const string PreferenceId = "PhysicsSandbox";
        private const string SaveDirectory = "physics-sandbox";
#endif
        internal readonly AiNative.UnityCore.Save.SaveService Saves = new AiNative.UnityCore.Save.SaveService(StoreName());

        internal static string StoreName()
        {
#if UNITY_EDITOR
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-runTests") >= 0) { return "physics-sandbox-tests"; }
#endif
            return SaveDirectory;
        }

        internal Task<AiNative.Save.SaveStatus> RetryOpenAsync() =>
            Saves.OpenAsync("default", SandboxFrontend.SaveModules, createIfMissing: false);

        private void OnSaveExitBlocked(AiNative.Save.SaveStatus status) => _owner?.ReportBlockedExit(status);

        private void RequestSave() => _owner?.RequestAutoSave();

        private Task<AiNative.Save.SaveStatus> BeforeExitAsync() =>
            _owner == null ? Task.FromResult(AiNative.Save.SaveStatus.Success) : _owner.SaveBeforeExitAsync();
        private readonly AssetsModule _assets = new AssetsModule();
        private UIModule _ui = null!;
        private AppCore _core = null!;
        private SandboxFrontend? _owner;
        public GameLanguage Language { get; private set; } = null!;
        internal GameInput Controls { get; private set; } = null!;
        internal IMessageClient Messages { get; private set; } = null!;
        private AssetScope? _bodyScope;
        private CancellationTokenSource? _lifetime;
        private Task _operation = Task.CompletedTask;
        internal bool Idle => _operation.IsCompleted;
        internal SandboxLoadState State { get; private set; }
        internal Exception? StartupError { get; private set; }
        private SandboxStartupError? _errorView;
        internal AssetDiagnostics Diagnostics => _assets.GetDiagnostics();

        internal static SandboxApplication Create()
        {
            var root = new GameObject("Sandbox Application");
            root.SetActive(false);
            var app = root.AddComponent<SandboxApplication>();
            try
            {
                app.Initialize();
                DontDestroyOnLoad(root);
                root.SetActive(true);
                return app;
            }
            catch
            {
                app.Controls?.Dispose();
                Destroy(root);
                throw;
            }
        }

        private void Initialize()
        {
            var input = gameObject.AddComponent<EventSystem>();
            Controls = new GameInput(input, GameActions.All, PreferenceId);
            // The 492-unit lobby needs the full reference height even in an ultrawide Game view.
            _ui = new UIModule(new UIOptions(closedCacheCapacity: 0, referenceResolution: new Vector2(1000, 510),
                matchWidthOrHeight: 1f), input);
            _ui.Register(new UIWindowDefinition<SandboxFrontView>("Assets/Presentation/SandboxFrontView", UIRole.Page,
                (view, _) => new SandboxFrontPresenter(view, _owner!, this)));
            Language = new GameLanguage(PreferenceId);
            var network = NetworkModule.TcpOnly(MultiplayerCodec.MaximumBytes);
            Messages = network;
            var core = AppCore.Inst;
            core.RegisterModule(Saves).RegisterModule(_assets).RegisterModule(_ui).RegisterModule(network);
            _core = core;
        }

        private readonly SandboxArenaCamera _arenaCamera = new();
        private void LateUpdate()
        {
            if (_owner?.ArenaFloor is Bounds floor && Camera.main is Camera camera &&
                _ui.TryGet<SandboxFrontView>(out var page, out _))
            { _arenaCamera.Fit(camera, (RectTransform)page.arenaStatus.transform.parent, floor); }
            else { _arenaCamera.Restore(); }
        }

        internal void Attach(SandboxFrontend scene, bool reloadCatalog = false)
        {
            if (_owner != null) { throw new InvalidOperationException("Another Sandbox scene is already connected."); }
            _owner = scene;
            StartupError = null;
            State = SandboxLoadState.Initializing;
            _lifetime = new CancellationTokenSource();
            _operation = LoadAsync(_operation, scene, _lifetime.Token, reloadCatalog).AsTask();
        }

        private async UniTask LoadAsync(Task previous, SandboxFrontend owner, CancellationToken token, bool reloadCatalog)
        {
            try
            {
                // 先发布操作，再处理可能让场景停用并解除绑定的启动错误。
                await UniTask.Yield();
                await previous;
                token.ThrowIfCancellationRequested();
                // 目录本身可能缺少预制体，用户重试时也要重新读取已经修复的目录。
                if (reloadCatalog || _core.State == AiNative.UnityCore.CoreState.Faulted)
                { await _core.RestartAsync(token); }
                else if (!_core.IsRunning) { await _core.RunAsync(token); }
                token.ThrowIfCancellationRequested();
                Saves.ExitBlocked -= OnSaveExitBlocked;
                Saves.ExitBlocked += OnSaveExitBlocked;
                Saves.SaveRequested -= RequestSave;
                Saves.SaveBeforeExit -= BeforeExitAsync;
                Saves.SaveRequested += RequestSave;
                Saves.SaveBeforeExit += BeforeExitAsync;
                var status = await Saves.OpenAsync("default", SandboxFrontend.SaveModules);
                token.ThrowIfCancellationRequested();
                if (status != AiNative.Save.SaveStatus.Success) { Debug.LogWarning("Local saves unavailable: " + status); }
                State = SandboxLoadState.LoadingAssets;
                var loader = LanguageAssets.From(_assets, "Assets/Localization/AiNativeBusiness",
                    releaseCatalogAfterRead: true);
                if (!await Language.LoadAsync(Language.Current, loader, cancellation: token))
                { throw new OperationCanceledException(token); }
                _bodyScope = _assets.CreateScope("Sandbox scene");
                var box = await _bodyScope.LoadAsync<GameObject>("Assets/Presentation/Box", token);
                var sphere = await _bodyScope.LoadAsync<GameObject>("Assets/Presentation/Sphere", token);
                token.ThrowIfCancellationRequested();
                var page = await _ui.PushAsync<SandboxFrontView>(token);
                token.ThrowIfCancellationRequested();
                if (!page.Succeeded)
                { throw new InvalidOperationException("Cannot open ball match menu: " + page.Error); }
                owner.Initialize(box.Value, sphere.Value);
                State = SandboxLoadState.Ready;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                // Detach 会等待本次操作。清理失败和加载失败都要可见，旧场景不可覆盖新场景的状态。
                Exception failure = error;
                try { await ReleaseSceneAsync(); }
                catch (Exception cleanup) { failure = new AggregateException(error, cleanup); }
                if (!token.IsCancellationRequested)
                {
                    StartupError = failure;
                    State = SandboxLoadState.Failed;
                    _errorView = gameObject.AddComponent<SandboxStartupError>();
                    string message = error is AssetException asset
                        ? $"{asset.Code} {asset.Address} {asset.Message}" : failure.Message;
                    _errorView.Show(Language, message, Retry);
                }
                Debug.LogException(failure);
            }
        }

        internal void Retry()
        {
            if (State != SandboxLoadState.Failed || _owner == null) { return; }
            var scene = _owner;
            Detach(scene);
            Attach(scene, reloadCatalog: true);
        }

        internal void Detach(SandboxFrontend scene)
        {
            if (!ReferenceEquals(scene, _owner)) { return; }
            _arenaCamera.Restore();
            State = SandboxLoadState.Closing;
            if (_errorView != null)
            {
                _errorView.enabled = false;
                Destroy(_errorView);
                _errorView = null;
            }
            _owner = null;
            var lifetime = _lifetime!;
            _lifetime = null;
            lifetime.Cancel();
            _operation = ClearAsync(_operation, lifetime).AsTask();
            _operation.AsUniTask().Forget(Debug.LogException);
        }

        private async UniTask ClearAsync(Task previous, CancellationTokenSource lifetime)
        {
            try
            {
                await previous;
                await ReleaseSceneAsync();
                if (_owner == null) { State = SandboxLoadState.Detached; }
            }
            finally { lifetime.Dispose(); }
        }

        private async UniTask ReleaseSceneAsync()
        {
            try
            {
                if (_core.IsRunning)
                {
                    var cleared = await _ui.ClearAsync();
                    if (!cleared.Succeeded) { throw new InvalidOperationException("Sandbox HUD clear rejected: " + cleared.Error); }
                }
            }
            finally
            {
                if (this != null) { Language.ReturnToStartup(); }
                if (_bodyScope != null) { await _bodyScope.CloseAsync(); }
                _bodyScope = null;
            }
        }

        private void OnDestroy()
        {
            Controls?.Dispose();
            Language?.Dispose();
            _arenaCamera.Restore();
            _owner = null;
            _lifetime?.Cancel();
            _lifetime?.Dispose();
            _lifetime = null;
            if (_core != null) { _core.CloseAsync().Forget(Debug.LogException); }
        }
    }
}
