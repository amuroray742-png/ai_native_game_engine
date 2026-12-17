#nullable enable
using System;
using AiNative.Input;
using AiNative.UnityCore.Input.UI;
using AiNative.Unity.Localization;
using System.Threading.Tasks;
using AiNative.UnityCore;
using AiNative.UnityCore.Assets;
using AiNative.UnityCore.Localization.Assets;
using AiNative.UnityCore.Network;
using AiNative.UnityCore.UI;
using AiNative.Multiplayer.Protocol.Serialization;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using System.Threading;

namespace AiNative.Examples.GridGame.Play
{
    // 应用依赖显式装配并跨场景重载复用，由应用实例持有。
    [DefaultExecutionOrder(50)]
    public sealed partial class GridUiApplication : MonoBehaviour
    {
        internal const float ResultDisplaySeconds = 3f;
        internal const string HudAddress = "Assets/UI/GridHud";
        internal AiNative.UnityCore.Core Core { get; private set; } = null!;
        internal UIModule UI { get; private set; } = null!;
        internal AiNative.UnityCore.Config.ConfigModule Configs { get; private set; } = null!;
        internal AssetsModule Assets { get; private set; } = null!;
        internal IMessageClient Messages { get; private set; } = null!;
        internal EventSystem Events { get; private set; } = null!;
        internal bool Idle => _operation.IsCompleted;
        internal Exception? LastError { get; private set; }
        private AssetScope? _boardScope;
        private Task _operation = Task.CompletedTask;
        private GridHudModel? _current;
        private GridHudModel _presenterModel = null!;
        internal GameInput Controls { get; private set; } = null!;
        private int _sampledFrame = -1;
        private InputFrame _frame;
        private PointerSample? _held;
        private IDisposable? _typing;

        private MonoBehaviour? _windowOwner;
        private CancellationTokenSource? _windowLifetime;
        private AsyncOperation? _navigation;
        public GameLanguage Language { get; private set; } = null!;

        internal void Navigate(string scene)
        {
            if (Switching || (_navigation != null && !_navigation.isDone)) { return; }
            _navigation = SceneManager.LoadSceneAsync(scene, LoadSceneMode.Single);
        }

        internal void AttachWindow<T>(MonoBehaviour owner) where T : UIView
        {
            _windowOwner = owner;
            _windowLifetime = new CancellationTokenSource();
            _operation = OpenWindowAsync<T>(_operation, _windowLifetime.Token).AsTask();
        }

        private async UniTask OpenWindowAsync<T>(Task previous, CancellationToken token) where T : UIView
        {
            await previous;
            if (token.IsCancellationRequested) { return; }
            try
            {
                var result = typeof(T) == typeof(GridMenu) ? await UI.PushAsync<T>(token) : await UI.OpenAsync<T>(token);
                if (!result.Succeeded && !token.IsCancellationRequested)
                { throw new InvalidOperationException("Cannot open " + typeof(T).Name + ": " + result.Error); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) { LastError = error; Debug.LogException(error); }
        }

        internal void DetachWindow(MonoBehaviour owner)
        {
            if (!ReferenceEquals(_windowOwner, owner)) { return; }
            if (owner is GridRemotePanel) { ResetBoard(); }
            _windowOwner = null;
            _windowLifetime!.Cancel();
            _windowLifetime.Dispose();
            _windowLifetime = null;
            _operation = ClearAsync(_operation).AsTask();
        }

        internal static GridUiApplication Create()
        {
            var root = new GameObject("Grid UI Application");
            root.SetActive(false);
            var app = root.AddComponent<GridUiApplication>();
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
            var input = new GameObject("Grid UI EventSystem");
            input.transform.SetParent(transform, false);
            Events = input.AddComponent<EventSystem>();
            Controls = new GameInput(Events, GameActions.All, "GridGame");
#if UNITY_EDITOR || DEVELOPMENT_BUILD || AINATIVE_ACCEPTANCE
            Controls.Tick = () => _windowOwner is GridRemotePanel panel ?
                panel.GetComponent<GridRemoteController>().Session?.Tick : _current?.Frame?.Tick;
            Controls.Conditions = new[] { "GridMenu.Ready", "Grid.Ready", "Grid.Selected", "GridRemote.Ready" };
            Controls.Condition = condition => condition switch
            {
                "GridMenu.Ready" => _windowOwner is GridMenuScene && Idle,
                "Grid.Ready" => _current?.Ready == true && _current.Settled,
                "Grid.Selected" => _current?.Selected != null,
                "GridRemote.Ready" => _windowOwner is GridRemotePanel panel && panel.GetComponent<GridRemoteController>().CanAct,
                _ => false
            };
#endif
            var core = AiNative.UnityCore.Core.Inst;
            Assets = new AssetsModule();
            UI = new UIModule(new UIOptions(closedCacheCapacity: 0, referenceResolution: new Vector2(900, 650)), Events);
            UI.Register(new UIWindowDefinition<GridHud>(HudAddress, UIRole.Hud,
                (view, assets) => new GridHudPresenter(view, _presenterModel, this)));
            string languageId = "GridGame";
#if AINATIVE_ACCEPTANCE
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-languageProbe") >= 0)
            { languageId = "GridGame.Acceptance"; }
#endif
            Language = new GameLanguage(languageId);
            _originalLanguage = Language.Current;
            UI.Register(new UIWindowDefinition<GridMenu>("Assets/UI/GridMenu", UIRole.Page,
                (view, assets) => new GridMenuPresenter(view, this), opaqueFullscreen: true));
            UI.Register(new UIWindowDefinition<GridRemoteView>("Assets/UI/GridRemoteView", UIRole.Hud,
                (view, assets) => new GridRemotePresenter(view, _windowOwner!.GetComponent<GridRemoteController>())));
            var network = NetworkModule.TcpOnly(MultiplayerCodec.MaximumBytes);
            Configs = new AiNative.UnityCore.Config.ConfigModule(GridSettings.GameConfigs.SchemaVersion,
                candidate => GridGameBootstrap.ReadGrid(candidate));
            core.RegisterModule(_saves);
            core.RegisterModule(Assets).RegisterModule(Configs).RegisterModule(UI).RegisterModule(network);
            Messages = network;
            Core = core;
            _operation = StartAsync().AsTask();
        }

        private async UniTask StartAsync()
        {
            var window = gameObject.AddComponent<StartupWindow>();
            var token = destroyCancellationToken;
            bool restart = false;
            while (!token.IsCancellationRequested)
            {
                bool retry = false;
                try
                {
                    window.Open(Language, () => { LastError = null; retry = true; });
                    if (restart) { await Core.RestartAsync(token); }
                    else { await Core.RunAsync(token); }
                    _saves.ExitBlocked -= OnSaveExitBlocked;
                    _saves.ExitBlocked += OnSaveExitBlocked;
                    _saves.SaveBeforeExit -= BeforeExitAsync;
                    _saves.SaveRequested -= RequestSave;
                    _saves.SaveBeforeExit += BeforeExitAsync;
                    _saves.SaveRequested += RequestSave;
                    window.Progress(75);
                    if (!LanguageProbe)
                    {
                        Language.RememberLanguage = value => _ = QueuePreferences(value, Controls.Profiles.Save());
                        Controls.RememberBindings = prefs => QueuePreferences(Language.Current, prefs);
                        var status = await SwitchAsync("default", startup: true);
                        if (status != AiNative.Save.SaveStatus.Success)
                        {
                            Debug.LogWarning("Player profile unavailable: " + status);
                        }
                    }
                    token.ThrowIfCancellationRequested();
                    var loader = LanguageAssets.From(Assets, "Assets/Localization/AiNativeBusiness",
                        releaseCatalogAfterRead: true);
                    if (!await Language.LoadAsync(Language.Current, loader, cancellation: token))
                    { throw new OperationCanceledException(token); }
                    LastError = null;
                    window.Close();
                    return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    if (token.IsCancellationRequested) { return; }
                    LastError = error;
                    Debug.LogException(error);
                    window.Fail(error is AssetException asset ? asset.Code.ToString() : "BOOT");
                }
                await UniTask.WaitUntil(() => retry, cancellationToken: token).SuppressCancellationThrow();
                restart = true;
            }
        }

        internal void Attach(GridHudModel model, string boardAddress, Action<GridBoardArt> startMatch)
        {
            if (_current != null) { throw new InvalidOperationException("A GridGame scene is already connected."); }
            _current = model;
            _operation = OpenAsync(_operation, model, boardAddress, startMatch).AsTask();
        }

        private async UniTask OpenAsync(Task previous, GridHudModel model, string boardAddress, Action<GridBoardArt> startMatch)
        {
            await previous;
            if (!model.Connected) { return; }
            try
            {
                if (LastError != null) { throw new InvalidOperationException("Previous UI operation failed.", LastError); }
                _presenterModel = model;
                var opened = await UI.OpenAsync<GridHud>(model.Token);
                if (!model.Connected) { return; }
                if (!opened.Succeeded) { throw new InvalidOperationException("Grid HUD open rejected: " + opened.Error); }
                _boardScope = Assets.CreateScope("Grid board");
                var board = await _boardScope.LoadAsync<GridBoardArt>(boardAddress, model.Token);
                if (!model.Connected) { return; }
                board.Value.Validate();
                startMatch(board.Value);
                model.MarkReady();
                var resume = _resume;
                _resume = null;
                if (resume != null && model.Board != null)
                {
                    await model.Board.LoadTurnAsync(resume.Slot, resume.Id);
                }
            }
            catch (OperationCanceledException) when (!model.Connected) { }
            catch (Exception error)
            {
                if (model.Connected)
                {
                    model.Error = error;
                    model.ShowFailure(error.Message);
                }
                Debug.LogException(error);
                await ClearAsync(Task.CompletedTask);
            }
        }

        internal void Detach(GridHudModel model)
        {
            if (!ReferenceEquals(_current, model)) { return; }
            // 在 PlaySceneHost 同步释放对局前，先撤销可从场景发起的命令。
            model.Dispose();
            _current = null;
            _operation = ClearAsync(_operation).AsTask();
        }

        private async UniTask ClearAsync(Task previous)
        {
            await previous;
            try
            {
                var result = await UI.ClearAsync();
                if (!result.Succeeded && Core.IsRunning)
                { throw new InvalidOperationException("Grid HUD clear rejected: " + result.Error); }
                _presenterModel = null!;
            }
            catch (Exception error) { LastError = error; Debug.LogException(error); }
            finally
            {
                if (_boardScope != null)
                {
                    try { await _boardScope.CloseAsync(); }
                    catch (Exception error) { LastError = error; Debug.LogException(error); }
                    _boardScope = null;
                }
            }
        }

        internal bool BlocksPointer(Vector2 screen) => Controls.UI.Hit(screen) != null;

        private void Update()
        {
            // EventSystem 先处理控件。每帧只采样一次，附加加载的观察客户端不参与消费。
            GameObject selected = Events.currentSelectedGameObject;
            if (selected != null && selected.TryGetComponent(out InputField field) && field.isFocused)
            { _typing ??= Controls.UI.Block("TextFocus", "Board", 100); }
            else { _typing?.Dispose(); _typing = null; }

            _frame = Controls.Devices.Sample();
            _sampledFrame = Time.frameCount;
            if (_frame.LostEvents != 0 || (_navigation != null && !_navigation.isDone))
            {
                _sampledFrame = -1;
                _held = null;
            }
        }

        internal bool OwnsBoard(GridRemotePanel panel) => _windowOwner == panel && panel.isActiveAndEnabled;

        internal void ResetBoard()
        {
            _sampledFrame = -1;
            _held = null;
            if (Controls.Devices.IsDisposed) { return; }
            // 场景或基线成功替换后，旧棋盘尚未采样的按下也须作废。
            Controls.UI.Block("BoardReplaced", "Board").Dispose();
        }

        internal bool TakeBoardClick(bool interactive, out Vector2 screen)
        {
            screen = default;
            if (_sampledFrame != Time.frameCount) { return false; }
            _sampledFrame = -1;
            if (!interactive) { _held = null; return false; }
            for (int i = 0; i < _frame.EventCount; i++)
            {
                InputEvent sample = _frame.EventAt(i);
                if (sample.ActionId != GameActions.Point.Id || sample.Pointer is not PointerSample point ||
                    point.Owner != "Scene") { continue; }
                if (point.Phase == ContactPhase.Down)
                {
                    _held ??= point;
                    continue;
                }
                if (!_held.HasValue || _held.Value.Id != point.Id) { continue; }
                if (point.Phase == ContactPhase.Cancel ||
                    (point.Position - _held.Value.Position).LengthSquared() >= Events.pixelDragThreshold * Events.pixelDragThreshold)
                { _held = null; continue; }
                if (point.Phase == ContactPhase.Up)
                {
                    _held = null;
                    screen = new Vector2(point.Position.X, point.Position.Y);
                    return true;
                }
            }
            if (_held.HasValue && Controls.Devices.Pointers.Owner(_held.Value.Id) != "Scene") { _held = null; }
            return false;
        }

        private void OnDestroy()
        {
            _typing?.Dispose();
            Controls?.Dispose();
            Language?.Dispose();
            _current?.Dispose();
            if (Core != null) { Core.CloseAsync().Forget(Debug.LogException); }
        }
    }
}
