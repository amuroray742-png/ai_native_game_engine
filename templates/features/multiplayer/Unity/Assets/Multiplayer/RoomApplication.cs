using System;
using System.Globalization;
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
    public sealed class RoomApplication : MonoBehaviour
    {
        public static Func<AssetsModule> CreateAssets = () => new AssetsModule();
        private static RoomApplication instance;
        internal GameSessionView Game { get; private set; }
        internal JsonRoomSession Session { get; private set; }
        internal event Action Attached;
        private NetworkModule network;
        private Core core;
        private EventSystem input;
        private EventSystem previousInput;
        private UIModule ui;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Register()
        {
            GameSessionView.Opening += Open;
        }

        private static void Open(GameSessionView game)
        {
            if (instance == null)
            {
                var root = new GameObject("Game room UI");
                DontDestroyOnLoad(root);
                instance = root.AddComponent<RoomApplication>();
                instance.Initialize(game);
            }
            else { instance.Attach(game); }
        }

        private void Initialize(GameSessionView game)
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
            core = Core.Inst;
            core.RegisterModule(CreateAssets()).RegisterModule(network).RegisterModule(ui);
            Attach(game);
            RunAsync().Forget(Debug.LogException);
        }

        private async UniTask RunAsync()
        {
            await core.RunAsync(this.GetCancellationTokenOnDestroy());
            var opened = await ui.PushAsync<RoomMenu>(this.GetCancellationTokenOnDestroy());
            if (!opened.Succeeded) { throw new InvalidOperationException("Room menu failed to open: " + opened.Error); }
        }

        private void Attach(GameSessionView game)
        {
            if (Game != null) { Detach(); }
            Game = game;
            Game.Closing += Detach;
            previousInput = EventSystem.current;
            if (previousInput != null && previousInput != input) { previousInput.enabled = false; }
            input.gameObject.SetActive(true);
            var module = game.Module;
            Session = new JsonRoomSession(network, module.Id, module.Version.ToString(CultureInfo.InvariantCulture));
            Attached?.Invoke();
        }

        private void Detach()
        {
            if (Game != null) { Game.Closing -= Detach; }
            Game = null;
            var retired = Session;
            Session = null;
            Attached?.Invoke();
            retired?.Dispose();
            if (input != null) { input.gameObject.SetActive(false); }
            if (previousInput != null) { previousInput.enabled = true; }
        }

        private void OnDestroy()
        {
            Detach();
            if (core != null) { core.CloseAsync().Forget(Debug.LogException); }
        }
    }
}
