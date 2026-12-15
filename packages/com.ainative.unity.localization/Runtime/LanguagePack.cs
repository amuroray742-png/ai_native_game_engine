#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Localization;
using UnityEngine;

namespace AiNative.Unity.Localization
{
    public sealed class StartupLanguage
    {
        public string? Override;
        public string? SystemLocale;
        public Dictionary<string, string> Mappings { get; } = new(StringComparer.OrdinalIgnoreCase);

        internal string Choose(TextCatalog catalog, string preference)
        {
            foreach (var requested in new[] { Override, preference, SystemLocale })
            {
                if (string.IsNullOrWhiteSpace(requested)) { continue; }
                string tag = requested!.Replace('_', '-');
                if (Mappings.TryGetValue(tag, out string mapped)) { tag = mapped; }
                while (!catalog.Supports(tag))
                {
                    int dash = tag.LastIndexOf('-');
                    if (dash < 0) { break; }
                    tag = tag.Substring(0, dash);
                }
                if (catalog.Supports(tag)) { return catalog.Resolve(tag); }
            }
            return catalog.Languages[0];
        }
    }

    /// <summary>候选词表及其资源由加载者一起移交。只在主线程创建和交还 Unity 对象。</summary>
    public sealed class LanguagePack : IDisposable
    {
        internal readonly TextCatalog Catalog;
        public readonly Font? Font;
        public readonly GameObject? Layout;
        public readonly string? Locale;
        private IDisposable? _owner;

        public LanguagePack(TextCatalog catalog, string? locale = null, Font? font = null,
            GameObject? layout = null, IDisposable? owner = null)
        {
            Catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            Locale = locale;
            Font = font;
            Layout = layout;
            _owner = owner;
        }

        public void Dispose()
        {
            var owner = _owner;
            _owner = null;
            owner?.Dispose();
        }
    }

    public delegate Task<LanguagePack> LoadLanguage(string language, IProgress<float>? progress, CancellationToken cancellation);
}
