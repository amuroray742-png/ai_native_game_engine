#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AiNative.UnityCore;
using AiNative.UnityCore.Assets;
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
    public sealed class GridUiApplication : MonoBehaviour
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
        private readonly List<RaycastResult> _hits = new List<RaycastResult>();

        private MonoBehaviour? _windowOwner;
        private CancellationTokenSource? _windowLifetime;
        private AsyncOperation? _navigation;
        private Font _font = null!;

        internal void Navigate(string scene)
        {
            if (_navigation != null && !_navigation.isDone) { return; }
            _navigation = SceneManager.LoadSceneAsync(scene, LoadSceneMode.Single);
        }

        internal void ApplyFont(UIView view)
        {
            foreach (var label in view.GetComponentsInChildren<Text>(true)) { label.font = _font; }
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
            try
            {
                var app = root.AddComponent<GridUiApplication>();
                app.Initialize();
                DontDestroyOnLoad(root);
                root.SetActive(true);
                return app;
            }
            catch
            {
                Destroy(root);
                throw;
            }
        }

        private void Initialize()
        {
            var input = new GameObject("Grid UI EventSystem");
            input.transform.SetParent(transform, false);
            Events = input.AddComponent<EventSystem>();
            input.AddComponent<StandaloneInputModule>();
            var core = AiNative.UnityCore.Core.Inst;
            Assets = new AssetsModule();
            UI = new UIModule(new UIOptions(closedCacheCapacity: 0, referenceResolution: new Vector2(900, 650)), Events);
            UI.Register(new UIWindowDefinition<GridHud>(HudAddress, UIRole.Hud,
                (view, assets) => new GridHudPresenter(view, _presenterModel, this)));
            _font = Font.CreateDynamicFontFromOSFont(new[] { "PingFang SC", "Microsoft YaHei", "Noto Sans CJK SC", "Arial Unicode MS" }, 20);
            UI.Register(new UIWindowDefinition<GridMenu>("Assets/UI/GridMenu", UIRole.Page,
                (view, assets) => new GridMenuPresenter(view, this), opaqueFullscreen: true));
            UI.Register(new UIWindowDefinition<GridRemoteView>("Assets/UI/GridRemoteView", UIRole.Hud,
                (view, assets) => new GridRemotePresenter(view, _windowOwner!.GetComponent<GridRemoteController>())));
            var network = NetworkModule.TcpOnly(MultiplayerCodec.MaximumBytes);
            Configs = new AiNative.UnityCore.Config.ConfigModule(GridSettings.GameConfigs.SchemaVersion,
                candidate => GridGameBootstrap.ReadGrid(candidate));
            core.RegisterModule(Assets).RegisterModule(Configs).RegisterModule(UI).RegisterModule(network);
            Messages = network;
            Core = core;
            _operation = StartAsync().AsTask();
        }

        private async UniTask StartAsync()
        {
            try { await Core.RunAsync(); }
            catch (Exception error) { LastError = error; Debug.LogException(error); }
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

        internal bool BlocksPointer(Vector2 screen)
        {
            _hits.Clear();
            Events.RaycastAll(new PointerEventData(Events) { position = screen }, _hits);
            return _hits.Count != 0;
        }

        private void OnDestroy()
        {
            _current?.Dispose();
            if (_font != null) { Destroy(_font); }
            if (Core != null) { Core.CloseAsync().Forget(Debug.LogException); }
        }
    }
}
