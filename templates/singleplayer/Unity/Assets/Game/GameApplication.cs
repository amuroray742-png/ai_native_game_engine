#nullable enable
using System;
using AiNative.Unity;
using Cysharp.Threading.Tasks;
using UnityEngine;
using Core = AiNative.UnityCore.Core;

namespace GameClient
{
    /// <summary>每次进入 Play 启动一次应用。增装功能时由游戏程序集补入相应装配文件。</summary>
    public static partial class GameApplication
    {
        private static UniTaskCompletionSource? _startup;
        private static GameSessionView? _view;
        private static Action<GameSessionView>? _attachSave;
        private static Action<GameSessionView>? _openMenu;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Reset()
        {
            _startup = null;
            _view = null;
            _attachSave = null;
            _openMenu = null;
        }

        internal static void Open(GameSessionView game)
        {
            if (_view == game) { return; }
            _view = game;
            OpenAsync(game).Forget(Debug.LogException);
        }

        private static async UniTask OpenAsync(GameSessionView game)
        {
            if (_startup == null)
            {
                // 先发布本轮完成信号，避免同步的启动回调再次装配。
                _startup = new UniTaskCompletionSource();
                StartAsync(_startup).Forget(Debug.LogException);
            }
            await _startup.Task;
            if (game == null || _view != game) { return; }
            _attachSave?.Invoke(game);
            if (game == null || _view != game) { return; }
            if (_openMenu == null) { game.StartLocal(); }
            else { _openMenu(game); }
        }

        private static async UniTask StartAsync(UniTaskCompletionSource completion)
        {
            GameObject? roomRoot = null;
            try
            {
                Core core = Core.Inst;
                ConfigureSave(core);
                ConfigureRooms(core, ref roomRoot);
                await core.RunAsync();
                if (roomRoot != null)
                {
                    roomRoot.transform.SetParent(core.RootGameObject!.transform, false);
                }
                completion.TrySetResult();
            }
            catch (Exception failure)
            {
                if (roomRoot != null) { UnityEngine.Object.Destroy(roomRoot); }
                if (_startup == completion)
                {
                    _attachSave = null;
                    _openMenu = null;
                }
                if (failure is OperationCanceledException canceled) { completion.TrySetCanceled(canceled.CancellationToken); }
                else { completion.TrySetException(failure); }
            }
        }

        static partial void ConfigureSave(Core core);
        static partial void ConfigureRooms(Core core, ref GameObject? roomRoot);
    }
}
