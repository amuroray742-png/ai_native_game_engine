using System;
using System.Collections;
using System.IO;
using AiNative.Localization;
using AiNative.Unity.Localization;
using AiNative.Unity.Localization.Editor;
using AiNative.UnityCore;
using AiNative.UnityCore.Assets;
using AiNative.UnityCore.Assets.Editor;
using AiNative.UnityCore.Localization;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace LocalizationAcceptance
{
    public sealed class IntegrationTests
    {
        private const string CatalogPath = "Assets/LocProbe";

        [Test]
        public void CheckRealPrefabDependencyChain()
        {
            var view = new GameObject("Boot", typeof(StartupWindow));
            var root = ScriptableObject.CreateInstance<StartupResources>();
            Directory.CreateDirectory("Assets/Resources");
            AssetDatabase.Refresh();
            try
            {
                root.Window = PrefabUtility.SaveAsPrefabAsset(view, "Assets/Boot.prefab").GetComponent<StartupWindow>();
                root.Catalog = AssetDatabase.LoadAssetAtPath<TextAsset>(CatalogPath + ".json");
                AssetDatabase.CreateAsset(root, "Assets/Resources/Startup.asset");
                StartupBuildCheck.Validate(root);
                root.BusinessFolders = new[] { "Assets/Boot.prefab" };
                var error = Assert.Throws<BuildFailedException>(() => StartupBuildCheck.Validate(root));
                StringAssert.Contains("Startup.asset -> Assets/Boot.prefab", error.Message);
            }
            finally
            {
                Object.DestroyImmediate(view);
                AssetDatabase.DeleteAsset("Assets/Resources/Startup.asset");
                AssetDatabase.DeleteAsset("Assets/Boot.prefab");
            }
        }

        [UnityTest]
        public IEnumerator MissingFontReleasesTheLoadedCatalogThenRetrySucceeds()
        {
            bool reload = !EditorSettings.enterPlayModeOptionsEnabled ||
                (EditorSettings.enterPlayModeOptions & EnterPlayModeOptions.DisableDomainReload) == 0;
            yield return new EnterPlayMode(expectDomainReload: reload);
            yield return UniTask.ToCoroutine(async () =>
            {
                var groups = ScriptableObject.CreateInstance<AssetGroups>();
                var file = AssetDatabase.LoadAssetAtPath<TextAsset>(CatalogPath + ".json");
                groups.Groups = new[] { new ResourceGroup { Id = "Text", Assets = new[] { new ResourceAddress { Asset = file } } } };
                var module = EditorAssets.Create(groups, EditorAssetLoadMode.AssetDatabase);
                Core.Inst.RegisterModule(module);
                try
                {
                    await Core.Inst.RunAsync();
                    using var language = new GameLanguage("Probe", JsonUtility.FromJson<TranslationTable>(file.text));
                    int before = module.GetDiagnostics().Ownership.Owners.Count;
                    try
                    {
                        await language.LoadAsync("en", LanguageAssets.From(module, CatalogPath, "Assets/Absent"));
                        Assert.Fail("Expected missing font");
                    }
                    catch (AssetException) { }
                    Assert.AreEqual(before, module.GetDiagnostics().Ownership.Owners.Count);
                    Assert.IsTrue(await language.LoadAsync("en", LanguageAssets.From(module, CatalogPath)));
                    Assert.Greater(module.GetDiagnostics().Ownership.Owners.Count, before);
                    language.ReturnToStartup();
                    Assert.AreEqual(before, module.GetDiagnostics().Ownership.Owners.Count);
                }
                finally
                {
                    await Core.Inst.CloseAsync();
                    Object.Destroy(groups);
                }
            });
            yield return new ExitPlayMode();
        }
    }
}
