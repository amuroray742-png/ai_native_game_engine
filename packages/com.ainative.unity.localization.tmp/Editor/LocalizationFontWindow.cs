using System;
using System.Linq;
using AiNative.Localization;
using TMPro;
using UnityEditor;
using UnityEngine;

namespace AiNative.Unity.Localization.TMP.Editor
{
    public sealed class LocalizationFontWindow : EditorWindow
    {
        private TextAsset _catalog;
        private TMP_FontAsset _asset;
        private Font _source;
        private string _language = "en", _report = "";

        [MenuItem("AI Native/Localization/Font coverage")]
        private static void Open() => GetWindow<LocalizationFontWindow>("字体覆盖");

        private void OnGUI()
        {
            _catalog = (TextAsset)EditorGUILayout.ObjectField("词表", _catalog, typeof(TextAsset), false);
            _language = EditorGUILayout.TextField("语言", _language);
            _asset = (TMP_FontAsset)EditorGUILayout.ObjectField("TMP 字体", _asset, typeof(TMP_FontAsset), false);
            _source = (Font)EditorGUILayout.ObjectField("授权源字体", _source, typeof(Font), false);
            using (new EditorGUI.DisabledScope(_catalog == null))
            {
                if (GUILayout.Button("检查主字体和回退字体") && _asset != null) { Inspect(false); }
                if (GUILayout.Button("生成新 TMP 字体") && _source != null) { Inspect(true); }
            }
            EditorGUILayout.HelpBox(_report, MessageType.Info);
        }

        private void Inspect(bool create)
        {
            var table = JsonUtility.FromJson<TranslationTable>(_catalog.text);
            uint[] required = FontCoverage.Characters(table, _language);
            if (create)
            {
                string path = EditorUtility.SaveFilePanelInProject("生成新字体", _source.name + "-" + _language, "asset", "仅使用获授权的源文件");
                if (path.Length == 0) { return; }
                if (System.IO.File.Exists(path)) { throw new InvalidOperationException("Choose a new font path."); }
                var asset = TMP_FontAsset.CreateFontAsset(_source);
                if (asset == null) { throw new InvalidOperationException("Font data unavailable."); }
                asset.TryAddCharacters(required, true);
                asset.atlasPopulationMode = AtlasPopulationMode.Static;
                try
                {
                    AssetDatabase.CreateAsset(asset, path);
                    AssetDatabase.AddObjectToAsset(asset.material, asset);
                    for (int i = 0; i < asset.atlasTextureCount; i++)
                    { AssetDatabase.AddObjectToAsset(asset.atlasTextures[i], asset); }
                    EditorUtility.SetDirty(asset);
                    AssetDatabase.SaveAssets();
                }
                catch
                {
                    if (AssetDatabase.GetAssetPath(asset) == path) { AssetDatabase.DeleteAsset(path); }
                    throw;
                }
                _asset = asset;
            }
            string characters = string.Concat(required.Select(c => char.ConvertFromUtf32((int)c)));
            _asset.HasCharacters(characters, out uint[] missing, true, false);
            missing ??= Array.Empty<uint>();
            _report = $"覆盖 {required.Length - missing.Length}/{required.Length}  " +
                string.Join(" ", missing.Select(c => "U+" + c.ToString("X4")));
        }
    }
}
