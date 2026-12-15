using System.Collections.Generic;
using UnityEngine.UI;

namespace AiNative.Unity.Localization
{
    // 由 Presenter 在 Resume 和 Suspend 之间持有。重建的视图也可按控件引用绑定。
    public sealed class StaticLabels
    {
        private readonly List<LocalizedLabel> _labels = new();

        public void Bind(GameLanguage language, Button button, string key) =>
            Bind(language, button.GetComponentInChildren<Text>(true), key);

        public void Bind(GameLanguage language, Text text, string key)
        {
            if (!text.TryGetComponent<LocalizedLabel>(out var label))
            { label = text.gameObject.AddComponent<LocalizedLabel>(); }
            label.Set(key);
            _labels.Add(label);
            label.Bind(language);
        }

        public void Clear()
        {
            foreach (var label in _labels)
            {
                if (label != null) { label.Unbind(); }
            }
            _labels.Clear();
        }
    }
}
