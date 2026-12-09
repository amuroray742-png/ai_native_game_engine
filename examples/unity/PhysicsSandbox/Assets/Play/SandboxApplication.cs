#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using AiNative.UnityCore.Assets;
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
    public sealed class SandboxApplication : MonoBehaviour
    {
        private readonly AssetsModule _assets = new AssetsModule();
        private UIModule _ui = null!;
        private AppCore _core = null!;
        private MonoBehaviour? _owner;
        private Font _font = null!;
        internal IMessageClient Messages { get; private set; } = null!;
        private SandboxScene _presenterScene = null!;
        private CancellationToken _presenterToken;
        private AssetScope? _bodyScope;
        private CancellationTokenSource? _lifetime;
        private Task _operation = Task.CompletedTask;
        internal bool Idle => _operation.IsCompleted;
        internal AssetDiagnostics Diagnostics => _assets.GetDiagnostics();

        internal static SandboxApplication Create()
        {
            var root = new GameObject("Sandbox Application");
            root.SetActive(false);
            try
            {
                var app = root.AddComponent<SandboxApplication>();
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
            var input = gameObject.AddComponent<EventSystem>();
            gameObject.AddComponent<StandaloneInputModule>();
            _ui = new UIModule(new UIOptions(closedCacheCapacity: 0, referenceResolution: new Vector2(1000, 510),
                matchWidthOrHeight: .55f), input);
            _ui.Register(new UIWindowDefinition<SandboxHud>("Assets/Presentation/SandboxHud", UIRole.Hud,
                (view, _) => new SandboxHudPresenter(view, _presenterScene, _presenterToken)));
            _ui.Register(new UIWindowDefinition<SandboxFrontView>("Assets/Presentation/SandboxFrontView", UIRole.Page,
                (view, _) => new SandboxFrontPresenter(view, (SandboxFrontend)_owner!, this)));
            _font = Font.CreateDynamicFontFromOSFont(new[] { "PingFang SC", "Microsoft YaHei", "Noto Sans CJK SC", "Arial Unicode MS" }, 20);
            var network = NetworkModule.TcpOnly(MultiplayerCodec.MaximumBytes);
            Messages = network;
            var core = AppCore.Inst;
            core.RegisterModule(_assets).RegisterModule(_ui).RegisterModule(network);
            _operation = core.RunAsync().AsTask();
            _core = core;
        }

        private readonly SandboxArenaCamera _arenaCamera = new();
        private readonly System.Collections.Generic.List<RaycastResult> _pointerHits = new();

        private void LateUpdate()
        {
            Bounds? floor = _owner switch
            {
                SandboxScene scene when scene.Ready => scene.Display.ArenaFloor,
                SandboxFrontend front => front.ArenaFloor,
                _ => null
            };
            if (floor is not Bounds arena || Camera.main is not Camera camera)
            { _arenaCamera.Restore(); return; }
            if (_owner is SandboxFrontend match && match.OnlineMode && match.Session.ArenaMatch &&
                _ui.TryGet<SandboxFrontView>(out var page, out _))
            { _arenaCamera.Fit(camera, (RectTransform)page.arenaStatus.transform.parent, arena, matchView: true); }
            else if (MatchTarget() is InputField target)
            { _arenaCamera.Fit(camera, (RectTransform)target.transform.parent, arena); }
            else { _arenaCamera.Restore(); }
        }

        private InputField? MatchTarget()
        {
            if (_ui.TryGet<SandboxHud>(out var hud, out _) && hud.isActiveAndEnabled) { return hud.Target; }
            if (_ui.TryGet<SandboxFrontView>(out var front, out _)) { return front.target; }
            return null;
        }

        internal void SelectBodyAt(SandboxDisplay display, Vector2 screen)
        {
            var target = MatchTarget();
            if (target == null || !target.isActiveAndEnabled) { return; }
            var events = EventSystem.current;
            _pointerHits.Clear();
            events.RaycastAll(new PointerEventData(events) { position = screen }, _pointerHits);
            if (_pointerHits.Count == 0 && display.TryPick(Camera.main.ScreenPointToRay(screen), out ulong id))
            { target.text = id.ToString(); }
        }

        internal void ApplyFont(UIView view)
        {
            foreach (var text in view.GetComponentsInChildren<Text>(true)) { text.font = _font; }
        }

        internal void Attach(MonoBehaviour scene)
        {
            if (_owner != null) { throw new InvalidOperationException("Another Sandbox scene is already connected."); }
            _owner = scene;
            _lifetime = new CancellationTokenSource();
            _operation = LoadAsync(_operation, scene, _lifetime.Token).AsTask();
        }

        private async UniTask LoadAsync(Task previous, MonoBehaviour owner, CancellationToken token)
        {
            try
            {
                // Publish the operation before a startup error can disable and detach the scene.
                await UniTask.Yield();
                await previous;
                token.ThrowIfCancellationRequested();
                _bodyScope = _assets.CreateScope("Sandbox scene");
                var box = await _bodyScope.LoadAsync<GameObject>("Assets/Presentation/Box", token);
                var sphere = await _bodyScope.LoadAsync<GameObject>("Assets/Presentation/Sphere", token);
                if (owner is SandboxFrontend front)
                {
                    front.Initialize(box.Value, sphere.Value);
                    var page = await _ui.PushAsync<SandboxFrontView>(token);
                    if (!page.Succeeded && !token.IsCancellationRequested) { throw new InvalidOperationException("Cannot open sandbox menu: " + page.Error); }
                    return;
                }
                var scene = (SandboxScene)owner;
                _presenterScene = scene;
                _presenterToken = token;
                var opened = await _ui.OpenAsync<SandboxHud>(token);
                token.ThrowIfCancellationRequested();
                if (!opened.Succeeded) { throw new InvalidOperationException("Sandbox HUD open rejected: " + opened.Error); }
                scene.StartWorld(box.Value, sphere.Value);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (token.IsCancellationRequested) { Debug.LogException(error); }
                else if (owner is SandboxScene scene) { scene.ReportStartupFailure(error); }
                else { Debug.LogException(error); }
            }
        }

        internal void Detach(MonoBehaviour scene)
        {
            if (!ReferenceEquals(scene, _owner)) { return; }
            _arenaCamera.Restore();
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
                if (_core.IsRunning)
                {
                    var cleared = await _ui.ClearAsync();
                    if (!cleared.Succeeded) { throw new InvalidOperationException("Sandbox HUD clear rejected: " + cleared.Error); }
                }
            }
            finally
            {
                lifetime.Dispose();
                if (_bodyScope != null) { await _bodyScope.CloseAsync(); }
                _bodyScope = null;
                _presenterScene = null!;
            }
        }

        private void OnDestroy()
        {
            _arenaCamera.Restore();
            if (_core != null) { _core.CloseAsync().Forget(Debug.LogException); }
        }
    }
}
