#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Unity.Multiplayer.Acceptance;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace AiNative.Examples.PhysicsPlay
{
    internal static class ArenaSmokeUi
    {
        internal static async UniTask Click(Button button)
        {
            var hits = new List<RaycastResult>();
            var rect = (RectTransform)button.transform;
            await Until(() =>
            {
                Canvas.ForceUpdateCanvases();
                var system = EventSystem.current;
                var pointer = new PointerEventData(system) { position = RectTransformUtility.WorldToScreenPoint(null, rect.TransformPoint(rect.rect.center)) };
                hits.Clear();
                system.RaycastAll(pointer, hits);
                if (!button.IsInteractable() || hits.Count == 0 || ExecuteEvents.GetEventHandler<IPointerClickHandler>(hits[0].gameObject) != button.gameObject)
                { return false; }
                ExecuteEvents.Execute(button.gameObject, pointer, ExecuteEvents.pointerClickHandler);
                return true;
            }, "click " + button.name);
        }

        private static async UniTask Until(Func<bool> predicate, string stage)
        {
            // Allow UI and network callbacks to run before sampling the next action.
            await UniTask.NextFrame();
            await TwoClientRun.WaitUntilAsync(predicate, stage, 35);
        }
    }
}
