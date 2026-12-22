#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Localization;
using UnityEngine;
using UnityEngine.UI;

namespace AiNative.Unity.Localization
{
    /// <summary>应用拥有一个实例。切换只刷新表现，只有显式确认才写入本机偏好。</summary>
    public sealed partial class GameLanguage : IDisposable
    {
        private TextCatalog _catalog;
        private readonly string _preference;
        private readonly Font _systemFont;
        private readonly Font[] _fonts;
        public Font CurrentFont => _business?.Font ?? _fonts[_index];
        private int _index;
        public string Current => Languages[_index];
        public IReadOnlyList<string> Languages => _catalog.Languages;
        public event Action? Changed;

        public GameLanguage(string game, string resource = "AiNativeLocalization", string? profileId = null)
            : this(game, ReadResource(resource), profileId: profileId) { }

        private static TranslationTable ReadResource(string resource)
        {
            var source = Resources.Load<TextAsset>(resource);
            if (source == null) { throw new InvalidOperationException("Missing language resource: " + resource); }
            return JsonUtility.FromJson<TranslationTable>(source.text);
        }

        /// <summary>省略档案标识使用原有游戏偏好。切换档案时释放旧实例并为新档案重新创建。</summary>
        public GameLanguage(string game, TranslationTable table, StartupLanguage? policy = null, TextOptions? options = null,
            string? profileId = null)
        {
            if (profileId != null && string.IsNullOrWhiteSpace(profileId))
            {
                throw new ArgumentException("Profile ID cannot be empty.", nameof(profileId));
            }
            _preference = profileId == null ? "AiNative.Language." + game :
                $"AiNative.Language.Profile.{game.Length}.{game}.{profileId}";
            _builtIn = _catalog = new TextCatalog(table, options);
            string initial = (policy ?? new StartupLanguage()).Choose(_catalog, PlayerPrefs.GetString(_preference, ""));
            _index = IndexOf(initial);
            _systemFont = Font.CreateDynamicFontFromOSFont(new[]
            {
                "PingFang SC", "Microsoft YaHei", "Noto Sans CJK SC", "Arial Unicode MS", "Arial"
            }, 20);
            _fonts = new Font[Languages.Count];
            for (int i = 0; i < _fonts.Length; i++) { _fonts[i] = FontFor(table, i); }
#if UNITY_EDITOR
            Register(game);
#endif
        }

        public int ArgumentCount(string key) => _catalog.ArgumentCount(key);
        public bool Contains(string key) => _catalog.Contains(key);
        public string RichText(string key, params object?[] arguments) =>
            _catalog.FormatForDisplay(Current, key, value => value.Replace("\\", "\\\u200b").Replace("<", "<\u200b"), arguments);

        public string this[string key] => _catalog.Get(Current, key);
        public string Format(string key, params object?[] arguments) => _catalog.Get(Current, key, arguments);

        public bool TryReadLegacy(out string? language)
        {
            language = null;
            if (!PlayerPrefs.HasKey(_preference)) { return true; }
            int index = IndexOf(PlayerPrefs.GetString(_preference));
            if (index < 0) { return false; }
            language = Languages[index];
            return true;
        }

        private int IndexOf(string language)
        {
            for (int i = 0; i < Languages.Count; i++)
            {
                if (string.Equals(language, Languages[i], StringComparison.OrdinalIgnoreCase)) { return i; }
            }
            return -1;
        }

        internal void SetStartupFont(int index, Font font) => _fonts[index] = font;

        private Font FontFor(TranslationTable table, int column)
        {
            string language = Languages[column];
            var font = Resources.Load<Font>("Localization/Fonts/" + language);
            if (font == null) { return _systemFont; }
            // 同一语言可能混有默认译文。整套字体先检查静态字形，避免切换后回退文本显示方框。
            foreach (TranslationRow row in table.Rows)
            {
                string value = row.Values[column];
                if (string.IsNullOrWhiteSpace(value)) { value = row.Values[0]; }
                foreach (char character in value)
                {
                    if (char.IsWhiteSpace(character) || font.HasCharacter(character)) { continue; }
                    Debug.LogWarning($"Font {font.name} lacks U+{(int)character:X4} for {language}/{row.Key}. Using system font.");
                    return _systemFont;
                }
            }
            return font;
        }

        private int NextIndex => (_index + 1) % Languages.Count;

        public void ShowNext(Button button, string nameKey)
        {
            button.gameObject.SetActive(Languages.Count > 1);
            Text label = button.GetComponentInChildren<Text>(true);
            label.font = _fonts[NextIndex];
            label.text = _catalog.Get(Languages[NextIndex], nameKey);
        }

        public void SelectNext() => Select(Languages[NextIndex], remember: true);

        public void ApplyFont(Component view)
        {
            foreach (var label in view.GetComponentsInChildren<Text>(true))
            {
                label.font = CurrentFont;
                if (label.GetComponentInParent<InputField>(true) != null) { continue; }
                label.resizeTextMaxSize = label.fontSize;
                label.resizeTextMinSize = Mathf.Min(12, label.fontSize);
                label.resizeTextForBestFit = true;
            }
        }

        public void Dispose()
        {
            if (_disposed) { return; }
            _disposed = true;
#if UNITY_EDITOR
            Sessions.Remove(this);
            _baseline = null;
            _trial = null;
#endif
            Changed = null;
            RememberLanguage = null;
            ReturnToStartup();
            if (_systemFont != null) { UnityEngine.Object.Destroy(_systemFont); }
        }
    }
}
