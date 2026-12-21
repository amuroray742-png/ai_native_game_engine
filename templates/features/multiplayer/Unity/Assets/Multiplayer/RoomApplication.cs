using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using AiNative.Hosting;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Unity;
using AiNative.Unity.Multiplayer;
using AiNative.UnityCore.Assets;
using AiNative.UnityCore.Network;
using AiNative.UnityCore.UI;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.EventSystems;
using Core = AiNative.UnityCore.Core;

namespace GameRooms
{
    public sealed partial class RoomApplication : MonoBehaviour
    {
        public static Func<AssetsModule> CreateAssets = () => new AssetsModule();
        internal GameSessionView Game { get; private set; }
        internal JsonRoomSession Session { get; private set; }
#if ROOM_UI_SMOKE && UNITY_STANDALONE_OSX
        public JsonRoomSession SmokeSession => Session;
#endif
        internal event Action Attached;
        internal event Action LocalEnded;
        private void OnLocalEnded() => LocalEnded?.Invoke();
        private IRoomPreview preview;
        private SnapshotClock clock;
        internal bool CanSubmit => preview?.CanSubmit ?? Session.CanAct;
        partial void ConfigurePrediction();

        /// <summary>切换配置指定的本机预览，继续按原顺序处理已排队的房间命令。</summary>
        public void SetPredictionEnabled(bool enabled)
        {
            if (preview == null) { throw new InvalidOperationException("Call UsePrediction before switching local prediction."); }
            preview.SetPredictionEnabled(enabled);
            Update();
        }

        public int FrameForwardSteps => preview?.FrameForwardSteps ?? 0;
        public int FrameReplaySteps => preview?.FrameReplaySteps ?? 0;

        public void UsePrediction<TWorld>(Func<JsonElement, TWorld> restore, Action<TWorld, JsonElement> apply,
            Action<TWorld> step, Func<TWorld, JsonElement> observe, int maximumStepsPerFrame = 24) where TWorld : class, IDisposable
        {
            if (Game.Module.Timing.TicksPerSecond <= 0 || preview != null)
            { throw new InvalidOperationException("Configure one prediction world for a fixed-step game."); }
            preview = new RoomPreview<TWorld>(Session, restore, apply, step, observe, maximumStepsPerFrame);
        }

        internal UniTask SubmitAsync(JsonElement input)
        {
            if (preview == null) { return Session.SubmitAsync(input); }
            var sent = preview.SubmitAsync(input);
            Update();
            return sent;
        }

        internal void ShowFrame(JsonElement state, JsonElement events)
        {
            if (preview != null && Session.Tick.HasValue)
            { clock = new SnapshotClock(Session.Tick.Value, Time.realtimeSinceStartupAsDouble, Game.Module.Timing.TicksPerSecond); }
            Game.ShowRemote(preview?.Observation(state) ?? state, events);
        }

        private void Update()
        {
            if (preview == null || Session.Status != "Running" || !Session.HasBaseline || !Session.Tick.HasValue) { return; }
            if (preview.Advance(clock.EstimateTick(Time.realtimeSinceStartupAsDouble, 24)))
            { Game.ShowRemotePreview(preview.Observation(Session.Observation)); }
        }

        private NetworkModule network;
        private EventSystem input;
        private EventSystem previousInput;
        private UIModule ui;

        public static RoomApplication Configure(Core core)
        {
            var root = new GameObject("Game room UI");
            try
            {
                var instance = root.AddComponent<RoomApplication>();
                instance.Initialize(core);
                DontDestroyOnLoad(root);
                return instance;
            }
            catch
            {
                Destroy(root);
                throw;
            }
        }

        public void Open(GameSessionView game)
        {
            Attach(game);
            if (!openingMenu && !ui.TryGet<RoomMenu>(out _, out _))
            {
                OpenMenuAsync().Forget(Debug.LogException);
            }
        }

        private bool openingMenu;

        private void Initialize(Core core)
        {
            Application.runInBackground = true;
            var eventObject = new GameObject("Room input");
            eventObject.SetActive(false);
            eventObject.transform.SetParent(transform, false);
            input = eventObject.AddComponent<EventSystem>();
            eventObject.AddComponent<StandaloneInputModule>();
            network = NetworkModule.TcpOnly(MultiplayerCodec.MaximumBytes);
            ui = new UIModule(new UIOptions(closedCacheCapacity: 0, referenceResolution: new Vector2(1000, 600)), input);
            ui.Register(new UIWindowDefinition<RoomMenu>("Assets/Multiplayer/RoomMenu", UIRole.Page,
                (view, _) => new RoomPresenter(view, this)));
            core.RegisterModule(CreateAssets()).RegisterModule(network).RegisterModule(ui);
        }

        private async UniTask OpenMenuAsync()
        {
            openingMenu = true;
            try
            {
                var opened = await ui.PushAsync<RoomMenu>(this.GetCancellationTokenOnDestroy());
                if (!opened.Succeeded) { throw new InvalidOperationException("Room menu failed to open: " + opened.Error); }
            }
            finally { openingMenu = false; }
        }

        private void Attach(GameSessionView game)
        {
            if (Game != null) { Detach(); }
            var module = game.Module;
            Session = new JsonRoomSession(network, module.Id, module.Version.ToString(CultureInfo.InvariantCulture));
            Game = game;
            Game.Closing += Detach;
            Game.LocalEnded += OnLocalEnded;
            previousInput = EventSystem.current;
            try
            {
                ConfigurePrediction();
                if (previousInput != null && previousInput != input) { previousInput.enabled = false; }
                input.gameObject.SetActive(true);
                Attached?.Invoke();
            }
            catch (Exception failure)
            {
                try { Detach(); }
                catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                throw;
            }
        }

        private void Detach()
        {
            if (Game != null)
            {
                Game.Closing -= Detach;
                Game.LocalEnded -= OnLocalEnded;
            }
            var oldPreview = preview;
            preview = null;
            Game = null;
            var retired = Session;
            Session = null;
            if (input != null) { input.gameObject.SetActive(false); }
            if (previousInput != null) { previousInput.enabled = true; }
            previousInput = null;
            var errors = new List<Exception>();
            try { oldPreview?.Dispose(); }
            catch (Exception error) { errors.Add(error); }
            try { Attached?.Invoke(); }
            catch (Exception error) { errors.Add(error); }
            try { retired?.Dispose(); }
            catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0) { throw new AggregateException(errors); }
        }

        private void OnDestroy()
        {
            Detach();
        }
    }
}
