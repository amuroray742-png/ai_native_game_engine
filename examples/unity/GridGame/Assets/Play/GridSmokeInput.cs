using System;
using System.Collections.Generic;
using System.IO;
using AiNative.UnityCore.UI;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace AiNative.Examples.GridGame.Play
{
    internal static class GridSmokeInput
    {
        internal static async UniTask<T> Window<T>() where T : UIView
        {
            float deadline = Time.realtimeSinceStartup + 40;
            while (Time.realtimeSinceStartup < deadline)
            {
                var app = UnityEngine.Object.FindFirstObjectByType<GridUiApplication>();
                if (app != null && app.LastError != null) { throw app.LastError; }
                if (app != null && app.Idle && app.UI.TryGet<T>(out var view, out _)) { return view; }
                await UniTask.NextFrame();
            }
            throw new TimeoutException("Window did not open: " + typeof(T).Name);
        }

        internal static async UniTask PressAsync(Button button)
        {
            // A newly opened window becomes visible to the GraphicRaycaster after its first canvas update.
            float deadline = Time.realtimeSinceStartup + 5;
            var hits = new List<RaycastResult>();
            var rect = (RectTransform)button.transform;
            while (true)
            {
                await UniTask.NextFrame();
                Canvas.ForceUpdateCanvases();
                var system = EventSystem.current;
                var pointer = new PointerEventData(system) { position = RectTransformUtility.WorldToScreenPoint(null, rect.TransformPoint(rect.rect.center)) };
                hits.Clear();
                system.RaycastAll(pointer, hits);
                if (button.IsInteractable() && hits.Count > 0 && ExecuteEvents.GetEventHandler<IPointerClickHandler>(hits[0].gameObject) == button.gameObject)
                {
                    ExecuteEvents.Execute(button.gameObject, pointer, ExecuteEvents.pointerClickHandler);
                    return;
                }
                if (Time.realtimeSinceStartup > deadline)
                {
                    string hit = hits.Count == 0 ? "none" : hits[0].gameObject.name;
                    throw new InvalidOperationException($"Cannot click {button.name} at {pointer.position}. Top hit: {hit}, interactable: {button.IsInteractable()}.");
                }
            }
        }

        internal static async UniTask Screenshot(string path)
        {
            // A Player may already accept UI input while its startup splash is fading over the scene.
            if (!Application.isEditor)
            {
                await UniTask.WaitUntil(() => SplashScreen.isFinished).Timeout(TimeSpan.FromSeconds(20));
            }
            await UniTask.NextFrame(PlayerLoopTiming.LastPostLateUpdate);
            ScreenCapture.CaptureScreenshot(path);
            float deadline = Time.realtimeSinceStartup + 15;
            while (!File.Exists(path) || new FileInfo(path).Length < 100)
            {
                if (Time.realtimeSinceStartup > deadline) { throw new TimeoutException(path); }
                await UniTask.NextFrame();
            }
        }
    }
}
