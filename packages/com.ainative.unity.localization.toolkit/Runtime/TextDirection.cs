#nullable enable
using UnityEngine;
using UnityEngine.UIElements;
using FontAsset = UnityEngine.TextCore.Text.FontAsset;

namespace AiNative.Unity.Localization.Toolkit
{
    /// <summary>字体由宿主持有。只修改指定文字，不翻转外层地图、图像或其他控件。</summary>
    public static class TextDirection
    {
        public static void Apply(TextElement element, FontAsset font, bool rtl, bool advanced = true)
        {
            element.languageDirection = rtl ? LanguageDirection.RTL : LanguageDirection.LTR;
            element.style.unityTextAlign = rtl ? TextAnchor.MiddleRight : TextAnchor.MiddleLeft;
            element.style.unityFontDefinition = FontDefinition.FromSDFFont(font);
            element.style.unityTextGenerator = advanced ? TextGeneratorType.Advanced : TextGeneratorType.Standard;
        }
    }
}
