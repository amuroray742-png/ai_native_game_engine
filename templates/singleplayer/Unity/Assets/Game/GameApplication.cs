using System;
using AiNative.Unity;
using Cysharp.Threading.Tasks;
using UnityEngine;
using Core = AiNative.UnityCore.Core;

namespace GameClient
{
    /// <summary>Single entry for all generated game presets. Extensions register before the first scene.</summary>
    public static class GameApplication
    {
        public static event Action<Core> Configure;
        public static event Action<GameSessionView> ViewReady;
        public static event Action<GameSessionView> OpenMenu;
        private static UniTask startup;
        private static bool started;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Reset()
        {
            Configure = null;
            ViewReady = null;
            OpenMenu = null;
            started = false;
            startup = default;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Register() => GameSessionView.Opening += Open;

        private static void Open(GameSessionView game) => OpenAsync(game).Forget(Debug.LogException);

        private static async UniTask OpenAsync(GameSessionView game)
        {
            if (!started)
            {
                Core core = Core.Inst;
                Configure?.Invoke(core);
                startup = core.RunAsync().Preserve();
                started = true;
            }
            await startup;
            if (game == null) { return; }
            ViewReady?.Invoke(game);
            if (OpenMenu == null) { game.StartLocal(); }
            else { OpenMenu(game); }
        }
    }
}
