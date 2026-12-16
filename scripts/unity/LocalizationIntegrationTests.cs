using System;
using System.Collections;
using System.IO;
using AiNative.Localization;
using AiNative.Unity.Localization;
using AiNative.Unity.Localization.Editor;
using AiNative.UnityCore;
using AiNative.UnityCore.Assets;
using AiNative.UnityCore.Assets.Editor;
using AiNative.UnityCore.Localization.Assets;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace LocalizationAcceptance
{
    public sealed partial class IntegrationTests
    {
        private const string CatalogPath = "Assets/LocProbe";

        [Test]
        public void MigrateOncePreviewAndUndo()
        {
            var item = new GameObject("Title", typeof(RectTransform), typeof(UnityEngine.UI.Text));
            try
            {
                var text = item.GetComponent<UnityEngine.UI.Text>();
                text.text = "Play";
                text.rectTransform.sizeDelta = new Vector2(240, 60);
                var rows = new[]
                {
                    new EditorRow { id = "Play", words = new[] { "Play", "Jouer" } },
                    new EditorRow { id = "PlayAgain", words = new[] { "Play", "Encore" } }
                };
                Assert.IsTrue(LocalizationWindow.Matches(rows[0], "jou"));
                var options = new System.Collections.Generic.List<BindingCandidate>(BindingMigration.Scan(item, rows));
                Assert.AreEqual(1, options.Count);
                Assert.IsEmpty(options[0].Key);
                options[0].Key = "Play";
                Assert.AreEqual(1, BindingMigration.Apply(options));
                Assert.AreEqual(0, BindingMigration.Apply(options));
                Assert.Throws<InvalidOperationException>(() => LocalizationWindow.CheckLiveBindings(
                    new[] { new EditorRow { id = "Play", delete = true } }));
                var page = new EditorResult { rows = rows, languages = new[] { "en", "fr" } };
                string prior = EditorJsonUtility.ToJson(text);
                bool dirty = item.scene.isDirty;
                var image = LocalizationPreview.Render(item, page, 1, 640, 360, out var notes);
                Assert.IsNotNull(image);
                Assert.IsTrue(Array.Exists(image.GetPixels32(), pixel => pixel.r > 180 && pixel.g > 180 && pixel.b > 180));
                Assert.AreEqual(dirty, item.scene.isDirty);
                Assert.AreEqual(prior, EditorJsonUtility.ToJson(text));
                const string assetPath = "Assets/TranslationPreviewTest.prefab";
                try
                {
                    var prefab = PrefabUtility.SaveAsPrefabAsset(item, assetPath);
                    string serialized = File.ReadAllText(assetPath);
                    var english = LocalizationPreview.Render(prefab, page, 0, 640, 360, out _);
                    var pseudo = LocalizationPreview.Render(prefab, page, 2, 640, 360, out _);
                    Assert.IsFalse(System.Linq.Enumerable.SequenceEqual(english.EncodeToPNG(), image.EncodeToPNG()));
                    Assert.IsFalse(System.Linq.Enumerable.SequenceEqual(english.EncodeToPNG(), pseudo.EncodeToPNG()));
                    Assert.AreEqual(serialized, File.ReadAllText(assetPath));
                    Object.DestroyImmediate(english);
                    Object.DestroyImmediate(pseudo);
                }
                finally { AssetDatabase.DeleteAsset(assetPath); }
                Object.DestroyImmediate(image);
                Undo.PerformUndo();
                Assert.IsNull(item.GetComponent<LocalizedLabel>());
            }
            finally { Object.DestroyImmediate(item); }
        }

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
        public IEnumerator ApproveFromEditorAndReadFromExcel() => UniTask.ToCoroutine(async () =>
        {
            string source = LocalizationTools.DefaultSource;
            string folder = Path.Combine(LocalizationTools.Repository, "ReviewCopy");
            Directory.CreateDirectory(folder);
            foreach (string name in new[] { "Strings.xlsx", "schema.json" })
            { File.Copy(Path.Combine(source, name), Path.Combine(folder, name), true); }
            var query = new TranslationRequest { op = "query" };
            var original = await TranslationTools.Send(folder, query);
            var row = Array.Find(original.items, item => item.id == "Single");
            Assert.AreEqual("Single player", row.@base);
            row.text = "Solo";
            Assert.AreEqual("ready", row.status);
            var request = new TranslationRequest { op = "preview", game = original.game, items = new[] { row } };
            var preview = await TranslationTools.Send(folder, request);
            Assert.AreEqual(1, preview.changes.Length);
            StringAssert.Contains("Solo", preview.catalog);
            request.op = "apply";
            request.revision = preview.revision;
            request.confirm = true;
            await TranslationTools.Send(folder, request);
            var after = await TranslationTools.Send(folder, query);
            var saved = Array.Find(after.items, item => item.id == "Single");
            Assert.AreEqual("Solo", saved.@base);
            Assert.AreEqual("approved", saved.review);
            row.text = "Unsubmitted";
            row.reason = "Too long";
            var merged = TranslationTools.KeepDrafts(new[] { row }, new[] { saved }, Array.Empty<Candidate>());
            Assert.AreEqual("Unsubmitted", merged[0].text);
            Assert.AreEqual("Too long", merged[0].reason);
            Assert.IsTrue(merged[0].stale);
            Assert.AreEqual("Solo", TranslationTools.KeepDrafts(merged, new[] { saved }, preview.changes)[0].text);
        });

        [UnityTest]
        public IEnumerator SaveExcelInTheSameSession()
        {
            bool reload = !EditorSettings.enterPlayModeOptionsEnabled ||
                (EditorSettings.enterPlayModeOptions & EnterPlayModeOptions.DisableDomainReload) == 0;
            yield return new EnterPlayMode(expectDomainReload: reload);
            yield return UniTask.ToCoroutine(async () =>
            {
                string file = Path.Combine(LocalizationTools.DefaultSource, "Strings.xlsx");
                byte[] before = File.ReadAllBytes(file);
                var startup = new TranslationTable { Languages = new[] { "zh-CN", "en" }, Rows = new[]
                { new TranslationRow { Key = "Single", Values = new[] { "启动", "Starting" } } } };
                using var service = new GameLanguage("AssetsDemo", startup, new StartupLanguage { Override = "en" });
                string displayed = "";
                using var label = new TextBinding(service, value => displayed = value);
                label.Set("Single");
                async UniTask Until(Func<bool> ready)
                {
                    float end = Time.realtimeSinceStartup + 20;
                    while (!ready() && Time.realtimeSinceStartup < end) { await UniTask.Yield(); }
                    Assert.IsTrue(ready(), LocalizationReload.Status);
                }
                try
                {
                    LocalizationReload.Schedule();
                    await Until(() => displayed == "Single player");
                    int writes = 0;
                    using var other = new TextBinding(service, _ => writes++);
                    other.Set("LanguageName");
                    long revision = service.Revision;
                    File.WriteAllText(file, "broken");
                    await Until(() => LocalizationReload.Status.Contains("ok"));
                    Assert.AreEqual(revision, service.Revision);
                    Assert.AreEqual("Single player", displayed);
                    File.WriteAllBytes(file, before);
                    File.Copy(Path.Combine(LocalizationTools.Repository, "Edited/Strings.xlsx"), file, true);
                    float start = Time.realtimeSinceStartup;
                    await Until(() => displayed == "Reloaded");
                    Debug.Log("Excel refresh ms " + (Time.realtimeSinceStartup - start) * 1000);
                    Assert.AreEqual(1, writes);
                    Assert.AreEqual("en", service.Current);
                    var report = await LocalizationTools.Send(LocalizationTools.DefaultSource, new EditorRequest { op = "list" });
                    await LocalizationReload.Publish(report.catalog.Replace("Reloaded", "Trial"), true);
                    Assert.AreEqual("Trial", displayed);
                    long stale = LocalizationReload.BeginTrial();
                    revision = service.Revision;
                    File.WriteAllBytes(file, before);
                    bool updated = false;
                    void Received() => updated = true;
                    LocalizationReload.Reloaded += Received;
                    try { await Until(() => updated); }
                    finally { LocalizationReload.Reloaded -= Received; }
                    Assert.AreEqual(revision, service.Revision);
                    LocalizationReload.EndTrial();
                    await LocalizationReload.Publish(report.catalog.Replace("Reloaded", "Stale"), true, stale);
                    Assert.AreEqual("Single player", displayed);
                    Assert.IsFalse(service.IsTryingText);
                    using var newcomer = new GameLanguage("AssetsDemo", startup, new StartupLanguage { Override = "en" });
                    string late = "";
                    using var lateLabel = new TextBinding(newcomer, value => late = value);
                    lateLabel.Set("Single");
                    var unchanged = report.catalog.Replace("Reloaded", "Single player");
                    await LocalizationReload.Publish(unchanged, false);
                    Assert.AreEqual("Single player", late);
                }
                finally { File.WriteAllBytes(file, before); }
            });
            yield return new ExitPlayMode();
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
