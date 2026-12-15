using System.Collections.Generic;
using System.Linq;
using AiNative.Localization;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace AiNative.Unity.Localization.Editor
{
    public sealed class StartupBuildCheck : IPreprocessBuildWithReport
    {
        public int callbackOrder => 0;
        public void OnPreprocessBuild(BuildReport report)
        {
            foreach (var id in AssetDatabase.FindAssets("t:StartupResources"))
            {
                string path = AssetDatabase.GUIDToAssetPath(id);
                if (!path.StartsWith("Assets/")) { continue; }
                Validate(AssetDatabase.LoadAssetAtPath<StartupResources>(path));
            }
        }

        public static void ValidateEmbedded(string path, params (string Key, int Arguments)[] required)
        {
            var asset = AssetDatabase.LoadAssetAtPath<TextAsset>(path);
            if (asset == null || !path.Contains("/Resources/"))
            { throw new BuildFailedException("Missing built-in catalog " + path); }
            var catalog = new TextCatalog(JsonUtility.FromJson<TranslationTable>(asset.text));
            if (catalog.MissingTranslations.Count != 0)
            { throw new BuildFailedException("Incomplete startup text in " + path); }
            foreach (var item in required)
            {
                if (!catalog.Contains(item.Key) || catalog.ArgumentCount(item.Key) != item.Arguments)
                { throw new BuildFailedException($"{path} -> {item.Key} needs {item.Arguments} arguments"); }
            }
        }

        public static void Validate(StartupResources root)
        {
            string path = AssetDatabase.GetAssetPath(root);
            if (!path.Contains("/Resources/")) { throw new BuildFailedException("Expected Resources at " + path); }
            try { root.Validate(); }
            catch (System.Exception error) { throw new BuildFailedException(path + " -> " + error.Message); }
            var seen = new HashSet<string>();
            void Visit(string current, string chain)
            {
                if (!seen.Add(current)) { return; }
                string next = chain + current;
                if (root.BusinessFolders.Any(prefix => current.StartsWith(prefix)) ||
                    AssetDatabase.LoadMainAssetAtPath(current) == null)
                { throw new BuildFailedException(next); }
                foreach (var child in AssetDatabase.GetDependencies(current, false))
                { Visit(child, next + " -> "); }
            }
            Visit(path, "");
        }
    }
}
