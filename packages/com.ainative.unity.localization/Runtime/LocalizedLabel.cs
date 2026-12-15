#nullable enable
using System;
using UnityEngine;
using UnityEngine.UI;

namespace AiNative.Unity.Localization
{
    [DisallowMultipleComponent, RequireComponent(typeof(Text))]
    public sealed class LocalizedLabel : MonoBehaviour
    {
        public string Key = "";
        public bool RichText;
        public bool ApplyFont = true;
        private GameLanguage? _language;
        private TextBinding? _binding;
        private object?[] _values = Array.Empty<object?>();

        public void Bind(GameLanguage language)
        {
            _language = language;
            Attach();
        }

        public void Set(string key, params object?[] values)
        {
            Key = key;
            _values = (object?[])values.Clone();
            if (!isActiveAndEnabled) { return; }
            if (_binding == null) { Attach(); }
            else { _binding.Set(Key, _values); }
        }

        private void Attach()
        {
            _binding?.Dispose();
            _binding = null;
            if (_language == null || !isActiveAndEnabled || Key.Length == 0) { return; }
            var label = GetComponent<Text>();
            if (label.GetComponentInParent<InputField>(true) != null)
            { throw new InvalidOperationException("Do not bind player input."); }
            var language = _language;
            bool rich = RichText;
            _binding = new TextBinding(language, value =>
            {
                label.supportRichText = rich;
                if (ApplyFont) { label.font = language.CurrentFont; }
                label.text = value;
            }, rich);
            if (_values.Length != 0 || !language.Contains(Key) || language.ArgumentCount(Key) == 0)
            { _binding.Set(Key, _values); }
        }

        public void Unbind() { _language = null; OnDisable(); }
        private void OnDisable() { _binding?.Dispose(); _binding = null; }
        private void OnEnable() => Attach();
    }
}
