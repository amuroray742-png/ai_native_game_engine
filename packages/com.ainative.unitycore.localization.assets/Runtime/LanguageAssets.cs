#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Localization;
using AiNative.Unity.Localization;
using AiNative.UnityCore.Assets;
using UnityEngine;

namespace AiNative.UnityCore.Localization.Assets
{
    /// <summary>由应用提供作用域。语言服务归还租约后，应用再关闭作用域。</summary>
    public static class LanguageAssets
    {
        private sealed class Leases : IDisposable
        {
            private readonly Stack<IDisposable> _items = new();
            public T Keep<T>(AssetLease<T> item) where T : UnityEngine.Object
            {
                _items.Push(item);
                return item.Value;
            }
            public void Dispose()
            {
                while (_items.Count != 0) { _items.Pop().Dispose(); }
            }
        }

        public static LoadLanguage From(IAssets assets, string catalog, string? font = null, string? layout = null,
            bool releaseCatalogAfterRead = false)
        {
            return async (language, progress, token) =>
            {
                string Address(string template) => template.Replace("{language}", language);
                var leases = new Leases();
                try
                {
                    var source = await assets.LoadAsync<TextAsset>(Address(catalog), token);
                    if (!releaseCatalogAfterRead) { leases.Keep(source); }
                    TranslationTable table;
                    try { table = JsonUtility.FromJson<TranslationTable>(source.Value.text); }
                    finally { if (releaseCatalogAfterRead) { source.Dispose(); } }
                    var texts = await Task.Run(() => new TextCatalog(table), token);
                    progress?.Report(0.5f);
                    var face = font == null ? null : leases.Keep(await assets.LoadAsync<Font>(Address(font), token));
                    var view = layout == null ? null : leases.Keep(await assets.LoadAsync<GameObject>(Address(layout), token));
                    token.ThrowIfCancellationRequested();
                    if ((font != null && face == null) || (layout != null && view == null))
                    { throw new InvalidOperationException("Missing language resources."); }
                    progress?.Report(1);
                    bool specific = catalog.Contains("{language}") || font != null || layout != null;
                    return new LanguagePack(texts, specific ? language : null, face, view, leases);
                }
                catch { leases.Dispose(); throw; }
            };
        }
    }
}
