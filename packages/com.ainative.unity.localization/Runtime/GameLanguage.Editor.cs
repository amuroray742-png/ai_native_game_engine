#if UNITY_EDITOR
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AiNative.Localization;

namespace AiNative.Unity.Localization
{
    public sealed partial class GameLanguage
    {
        // 仅供 Editor 桥接。正式包不持有活动实例列表、临时内容或文件路径。
        private static readonly List<GameLanguage> Sessions = new();
        private TextCatalog? _baseline;
        private TextCatalog? _trial;
        private HashSet<string>? _affected;
        private string _editorGame = "";
        private long _applied, _affectedRevision;
        public bool IsTryingText => _trial != null;
        public static GameLanguage[] ForEditor(string game) => Sessions.FindAll(item => item._editorGame == game).ToArray();

        private void Register(string game)
        {
            _editorGame = game;
            Sessions.Add(this);
        }

        public bool AcceptsEditorTable(TextCatalog candidate, long version)
        {
            return !_disposed && version > _applied && candidate.Languages.SequenceEqual(_builtIn.Languages)
                && candidate.Includes(_baseline ?? _business?.Catalog ?? _builtIn);
        }

        public bool PublishEditorTable(TextCatalog candidate, long version, bool trial, HashSet<string>? affected = null)
        {
            if (!AcceptsEditorTable(candidate, version)) { return false; }
            if (_baseline == null) { affected = null; }
            _applied = version;
            if (trial) { _trial = candidate; }
            else { _baseline = candidate; }
            if (!trial && _trial != null) { return true; }
            _catalog = candidate;
            _affected = affected;
            _affectedRevision = Revision + 1;
            try { Notify(); }
            finally { _affected = null; }
            return true;
        }

        public void EndTrial()
        {
            if (_trial == null) { return; }
            _trial = null;
            _catalog = _baseline ?? _business?.Catalog ?? _builtIn;
            Notify();
        }

        internal bool Affected(string key, object?[] arguments)
        {
            if (_affectedRevision != Revision || _affected == null || _affected.Contains(key)) { return true; }
            foreach (var value in arguments)
            {
                if (value is TextReference) { return true; }
            }
            return false;
        }
    }
}
#endif
