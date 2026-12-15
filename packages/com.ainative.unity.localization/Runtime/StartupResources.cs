#nullable enable
using System;
using System.Linq;
using AiNative.Localization;
using UnityEngine;

namespace AiNative.Unity.Localization
{
    [CreateAssetMenu(menuName = "Localization/Startup Resources")]
    public sealed class StartupResources : ScriptableObject
    {
        public StartupWindow Window = null!;
        public TextAsset Catalog = null!;
        public string[] Languages = { "zh-CN", "en" };
        public Font[] Fonts = Array.Empty<Font>();
        public Texture2D[] Images = Array.Empty<Texture2D>();
        public string[] BusinessFolders = { "Assets/Localization/" };

        public TranslationTable Validate()
        {
            if (Window == null || Catalog == null || Images.Any(x => x == null) ||
                (Fonts.Length != 0 && (Fonts.Length != Languages.Length || Fonts.Any(x => x == null))))
            { throw new FormatException("Invalid startup dependencies."); }
            var table = JsonUtility.FromJson<TranslationTable>(Catalog.text);
            var catalog = new TextCatalog(table);
            if (!Languages.SequenceEqual(catalog.Languages) || catalog.MissingTranslations.Count > 0)
            { throw new FormatException("Incomplete startup languages."); }
            Window.Validate(catalog);
            return table;
        }

        public GameLanguage CreateLanguage(string game, StartupLanguage? policy = null)
        {
            var language = new GameLanguage(game, Validate(), policy);
            for (int i = 0; i < Fonts.Length; i++) { language.SetStartupFont(i, Fonts[i]); }
            return language;
        }

        public StartupWindow Show(GameLanguage language, Action retry)
        {
            var window = Instantiate(Window);
            window.gameObject.SetActive(true);
            window.Open(language, retry);
            return window;
        }

        public static StartupWindow Emergency(string code, Action retry)
        {
            var window = new GameObject("Startup failure").AddComponent<StartupWindow>();
            window.Open(null, retry);
            window.Fail(code);
            return window;
        }
    }
}
