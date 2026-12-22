#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Localization;
using UnityEngine;

namespace AiNative.Unity.Localization
{
    public sealed partial class GameLanguage
    {
        private readonly TextCatalog _builtIn;
        private LanguagePack? _business;
        private readonly LinkedList<LanguagePack> _cache = new();
        private CancellationTokenSource? _pending;
        private bool _disposed;
        private int _capacity;
        public int CacheCapacity
        {
            get => _capacity;
            set { _capacity = Math.Max(0, value); Trim(); }
        }
        public long Revision { get; private set; }
        public GameObject? Layout => _business?.Layout;
        public bool BusinessReady => _business != null;
        public string ActualLanguage(string key) => _catalog.SourceLanguage(Current, key);

        private void Notify()
        {
            Revision++;
            if (Changed == null) { return; }
            foreach (Action callback in Changed.GetInvocationList())
            {
                if (_disposed) { break; }
                try { callback(); }
                catch (Exception error) { Debug.LogException(error); }
            }
        }

        private void CancelPending()
        {
            var pending = _pending;
            _pending = null;
            pending?.Cancel();
        }

        private void Trim()
        {
            while (_cache.Count > _capacity)
            {
                var pack = _cache.Last.Value;
                _cache.RemoveLast();
                pack.Dispose();
            }
        }

        public Action<string>? RememberLanguage { get; set; }

        private void Commit(LanguagePack? pack, int index, bool remember)
        {
            if (remember && RememberLanguage != null) { RememberLanguage(Languages[index]); }
            else if (remember)
            {
                PlayerPrefs.SetString(_preference, Languages[index]);
                PlayerPrefs.Save();
            }
            if (_business == pack && _index == index) { return; }
            var previous = _business;
            _index = index;
            _business = pack;
            _catalog = pack?.Catalog ?? _builtIn;
#if UNITY_EDITOR
            _catalog = _trial ?? _baseline ?? _catalog;
#endif
            Notify();
            if (previous == null || previous == pack) { return; }
            if (!_disposed && _business == pack && pack != null && previous.Locale != null && previous.Locale != Current)
            {
                _cache.AddFirst(previous);
                Trim();
            }
            else { previous.Dispose(); }
        }

        public bool Select(string language, bool remember = false)
        {
            int index = IndexOf(language);
            if (_disposed || index < 0) { return false; }
            var target = _business;
            if (target?.Locale != null && target.Locale != Languages[index])
            {
                target = _cache.FirstOrDefault(p => p.Locale == Languages[index]);
                if (target == null) { return false; }
                _cache.Remove(target);
            }
            CancelPending();
            Commit(target, index, remember);
            return true;
        }

        private sealed class RequestProgress : IProgress<float>
        {
            private readonly Action<float> _report;
            internal RequestProgress(Action<float> report) => _report = report;
            public void Report(float value) => _report(value);
        }

        public async Task<bool> LoadAsync(string language, LoadLanguage load, bool remember = false,
            IProgress<float>? progress = null, CancellationToken cancellation = default)
        {
            int index = IndexOf(language);
            if (_disposed || index < 0 || cancellation.IsCancellationRequested) { return false; }
            CancelPending();
            using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            _pending = request;
            LanguagePack? candidate = null;
            try
            {
                var guarded = progress == null ? null : new RequestProgress(value =>
                {
                    if (_pending == request && !request.IsCancellationRequested) { progress.Report(value); }
                });
                candidate = await load(Languages[index], guarded, request.Token);
                if (_disposed || _pending != request || request.IsCancellationRequested) { return false; }
                if (candidate == null || !candidate.Catalog.Languages.SequenceEqual(_builtIn.Languages) ||
                    (candidate.Locale != null && candidate.Locale != Languages[index]) ||
                    !candidate.Catalog.Includes(_builtIn) || candidate.Catalog.MissingTranslations.Count != 0)
                { throw new FormatException("Incompatible or incomplete language pack."); }
                _pending = null;
                var stale = _cache.FirstOrDefault(p => p.Locale == Languages[index]);
                if (stale != null) { _cache.Remove(stale); stale.Dispose(); }
                Commit(candidate, index, remember);
                candidate = null;
                return true;
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { return false; }
            finally
            {
                if (_pending == request) { _pending = null; }
                candidate?.Dispose();
            }
        }

        public void ReturnToStartup()
        {
            CancelPending();
            foreach (var pack in _cache) { pack.Dispose(); }
            _cache.Clear();
            Commit(null, _index, false);
        }
    }
}
