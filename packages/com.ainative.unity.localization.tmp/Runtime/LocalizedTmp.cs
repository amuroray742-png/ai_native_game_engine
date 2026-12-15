#nullable enable
using System;
using TMPro;
using UnityEngine;

namespace AiNative.Unity.Localization.TMP
{
    [DisallowMultipleComponent]
    public sealed class LocalizedTmp : MonoBehaviour
    {
        public string Key = "";
        public bool RichText;
        public TMP_FontAsset[] Fonts = Array.Empty<TMP_FontAsset>();
        private GameLanguage? _language;
        private TextBinding? _binding;
        private object?[] _values = Array.Empty<object?>();

        public void Bind(GameLanguage language)
        {
            Unbind();
            _language = language;
            if (isActiveAndEnabled) { OnEnable(); }
        }

        public void Set(string key, params object?[] arguments)
        {
            Key = key;
            _values = (object?[])arguments.Clone();
            if (!isActiveAndEnabled) { return; }
            if (_binding != null) { _binding.Set(key, _values); }
            else { OnEnable(); }
        }

        private void OnEnable()
        {
            var language = _language;
            if (language == null || Key.Length == 0 || _binding != null) { return; }
            var label = GetComponent<TMP_Text>();
            if (label == null || label.GetComponentInParent<TMP_InputField>(true) != null)
            { throw new InvalidOperationException("Expected a non-editable TMP label."); }
            if (Fonts.Length != 0 && Fonts.Length != language.Languages.Count)
            { throw new InvalidOperationException("Expected a font per language."); }
            bool rich = RichText;
            _binding = new TextBinding(language, value =>
            {
                label.richText = rich;
                for (int i = 0; i < Fonts.Length; i++)
                {
                    if (language.Current == language.Languages[i]) { label.font = Fonts[i]; }
                }
                label.text = value;
            }, rich);
            if (_values.Length != 0 || !language.Contains(Key) || language.ArgumentCount(Key) == 0)
            { _binding.Set(Key, _values); }
        }

        private void OnDisable() { _binding?.Dispose(); _binding = null; }
        public void Unbind() { OnDisable(); _language = null; }
    }
}
