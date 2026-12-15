#nullable enable
using System;

namespace AiNative.Unity.Localization
{
    /// <summary>调用方保留业务值，只有本绑定写入最终标签。窗口缓存时暂停，恢复后立即重绘。</summary>
    public sealed class TextBinding : IDisposable
    {
        private readonly GameLanguage _language;
        private readonly bool _rich;
        private Action<string>? _write;
        private string? _key;
        private object?[] _arguments = Array.Empty<object?>();
        private bool _active, _paused;
        private string? _last;
        private long _revision = -1;
        public string? Key => _key;

        public TextBinding(GameLanguage language, Action<string> write, bool rich = false)
        {
            _language = language ?? throw new ArgumentNullException(nameof(language));
            _write = write ?? throw new ArgumentNullException(nameof(write));
            _rich = rich;
        }

        public void Set(string key, params object?[] values)
        {
            if (_write == null) { throw new ObjectDisposedException(nameof(TextBinding)); }
            _key = key;
            _arguments = values.Length == 0 ? Array.Empty<object?>() : (object?[])values.Clone();
            if (_paused) { return; }
            if (!_active) { Resume(); }
            else { Refresh(); }
        }

        private void OnChanged()
        {
#if UNITY_EDITOR
            if (_key != null && _revision >= 0 && !_language.Affected(_key, _arguments)) { return; }
#endif
            Refresh();
        }

        public void Refresh()
        {
            if (!_active || _key == null) { return; }
            string text = _rich ? _language.RichText(_key, _arguments) : _language.Format(_key, _arguments);
            if (_last == text && _revision == _language.Revision) { return; }
            _write?.Invoke(text);
            _last = text;
            _revision = _language.Revision;
        }

        public void Pause()
        {
            _paused = true;
            if (!_active) { return; }
            _language.Changed -= OnChanged;
            _active = false;
        }

        public void Resume()
        {
            if (_write == null || _active) { return; }
            _paused = false;
            _active = true;
            _revision = -1;
            _language.Changed += OnChanged;
            try { Refresh(); }
            catch { Pause(); _paused = false; throw; }
        }

        public void Dispose()
        {
            Pause();
            _write = null;
            _arguments = Array.Empty<object?>();
        }
    }
}
