using UnityEngine;
using UnityEngine.UI;

namespace AiNative.Unity.Localization
{
    public static class LanguageButton
    {
        /// <summary>复用菜单按钮样式，不复制原按钮的事件与输入标识。调用方负责绑定和释放。</summary>
        public static Button Create(Button style)
        {
            var root = new GameObject("Language", typeof(RectTransform), typeof(Image), typeof(Button));
            root.transform.SetParent(style.transform.parent, false);
            var background = root.GetComponent<Image>();
            background.color = style.image.color;
            background.sprite = style.image.sprite;
            background.type = style.image.type;
            var button = root.GetComponent<Button>();
            button.targetGraphic = background;
            button.colors = style.colors;
            var label = new GameObject("Caption", typeof(RectTransform), typeof(Text)).GetComponent<Text>();
            label.transform.SetParent(root.transform, false);
            label.rectTransform.anchorMin = Vector2.zero;
            label.rectTransform.anchorMax = Vector2.one;
            label.rectTransform.offsetMin = label.rectTransform.offsetMax = Vector2.zero;
            label.alignment = TextAnchor.MiddleCenter;
            label.color = style.GetComponentInChildren<Text>(true).color;
            label.fontSize = 17;
            label.raycastTarget = false;
            return button;
        }
    }
}
