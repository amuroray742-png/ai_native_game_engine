#nullable enable
using System;
using UnityEngine;
using UnityEngine.UI;

namespace AiNative.Unity.Localization
{
    // IMGUI 的 TextCore 路径不能可靠加载 macOS 动态系统字体。文字由 uGUI 生成，点击不依赖 EventSystem。
    public sealed class StartupPanel : IDisposable
    {
        private readonly GameObject _root;
        private readonly Text _message;
        private readonly Text _retry;

        public StartupPanel(Transform parent, Texture2D? background = null)
        {
            _root = new GameObject("Built-in startup", typeof(RectTransform), typeof(Canvas));
            _root.transform.SetParent(parent, false);
            var canvas = _root.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 32767;
            var panel = Element<RawImage>("Background", _root.transform);
            Stretch(panel.rectTransform);
            panel.texture = background;
            panel.color = background == null ? new Color32(16, 27, 45, 255) : Color.white;
            _message = Element<Text>("Message", panel.transform);
            Stretch(_message.rectTransform);
            _message.rectTransform.offsetMin = new Vector2(20, 80);
            _message.rectTransform.offsetMax = new Vector2(-20, -20);
            _message.fontSize = 22;
            var button = Element<Image>("Retry", panel.transform);
            button.rectTransform.sizeDelta = new Vector2(180, 48);
            button.rectTransform.anchoredPosition = new Vector2(0, -89);
            button.color = new Color32(27, 109, 150, 255);
            _retry = Element<Text>("Caption", button.transform);
            Stretch(_retry.rectTransform);
            _retry.fontSize = 20;
            foreach (var text in new[] { _message, _retry })
            {
                text.color = Color.white;
                text.alignment = TextAnchor.MiddleCenter;
                text.supportRichText = false;
            }
        }

        private static T Element<T>(string name, Transform parent) where T : Graphic
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(T));
            go.transform.SetParent(parent, false);
            var element = go.GetComponent<T>();
            element.raycastTarget = false;
            return element;
        }

        private static void Stretch(RectTransform rect)
        {
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = rect.offsetMax = Vector2.zero;
        }

        public void Show(Font? font, string message, string? retry)
        {
            _message.font = _retry.font = font ?? Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            _message.text = message;
            _retry.text = retry ?? "";
            _retry.transform.parent.gameObject.SetActive(retry != null);
        }

        public bool Clicked()
        {
            var rect = new Rect(Screen.width * 0.5f - 90, Screen.height * 0.5f + 65, 180, 48);
            return _retry.gameObject.activeInHierarchy && GUI.Button(rect, GUIContent.none, GUIStyle.none);
        }

        public void Dispose()
        {
            if (_root == null) { return; }
            _root.SetActive(false);
            UnityEngine.Object.Destroy(_root);
        }
    }
}
