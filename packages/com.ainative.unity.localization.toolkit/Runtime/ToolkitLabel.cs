#nullable enable
using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace AiNative.Unity.Localization.Toolkit
{
    public sealed class ToolkitLabel : IDisposable
    {
        private readonly Label _label;
        private readonly TextBinding _binding;
        public ToolkitLabel(GameLanguage language, Label label, bool rich = false, Func<string, Font>? font = null)
        {
            _label = label;
            _binding = new TextBinding(language, value =>
            {
                label.enableRichText = rich;
                if (font != null) { label.style.unityFont = font(language.Current); }
                label.text = value;
            }, rich);
            label.RegisterCallback<AttachToPanelEvent>(Attach);
            label.RegisterCallback<DetachFromPanelEvent>(Detach);
        }

        public void Set(string key, params object?[] arguments) => _binding.Set(key, arguments);
        private void Attach(AttachToPanelEvent evt) => _binding.Resume();
        private void Detach(DetachFromPanelEvent evt) => _binding.Pause();

        public void Dispose()
        {
            _label.UnregisterCallback<AttachToPanelEvent>(Attach);
            _label.UnregisterCallback<DetachFromPanelEvent>(Detach);
            _binding.Dispose();
        }
    }
}
