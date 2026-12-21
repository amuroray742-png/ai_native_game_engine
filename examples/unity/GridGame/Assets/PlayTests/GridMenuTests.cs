using System;
using System.Collections;
using Object = UnityEngine.Object;
using AiNative.Examples.GridGame.Play;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;
using AiNative.Unity.Localization;

namespace AiNative.Examples.GridGame.PlayTests
{
    public sealed class GridMenuTests
    {
        [UnityTest]
        public IEnumerator MenuStartsWithTheDefaultProfileInstalled()
        {
            yield return SceneManager.LoadSceneAsync("GridGame");
            yield return GridSmokeInput.Window<GridMenu>().ToCoroutine();
            var app = Object.FindFirstObjectByType<GridUiApplication>();
            Assert.AreEqual("default", app.Player?.Image.ProfileId);
            Assert.NotNull(app.Language.RememberLanguage);
            Assert.NotNull(app.Controls.RememberBindings);
        }

        [UnityTest]
        public IEnumerator ProfileSwitchBlocksNavigationUntilPreferencesAreInstalled()
        {
            yield return SceneManager.LoadSceneAsync("GridGame");
            yield return GridSmokeInput.Window<GridMenu>().ToCoroutine();
            var app = Object.FindFirstObjectByType<GridUiApplication>();
            var switching = app.SwitchPlayerAsync("navigation");
            app.Navigate("GridGameSingle");
            yield return new WaitUntil(() => switching.IsCompleted);
            yield return null;
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, switching.Result);
            Assert.AreEqual("GridGame", SceneManager.GetActiveScene().name);
            var restore = app.SwitchPlayerAsync("default");
            yield return new WaitUntil(() => restore.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, restore.Result);
        }

        [UnityTest]
        public IEnumerator SwitchingProfilesRetiresOldPreferenceCallbacks() => UniTask.ToCoroutine(async () =>
        {
            await SceneManager.LoadSceneAsync("GridGame");
            await GridSmokeInput.Window<GridMenu>();
            var app = Object.FindFirstObjectByType<GridUiApplication>();
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, await app.SwitchPlayerAsync("alpha"));
            Assert.IsTrue(app.Language.Select("en", remember: true));
            var bindings = app.Controls.Profiles;
            bindings.Rebind("cancel.key", "F6");
            app.Controls.ApplyEdit(bindings);
            app.Controls.SavePreferences();
            var oldLanguage = app.Language.RememberLanguage;
            var oldBindings = app.Controls.RememberBindings;
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, await app.SwitchPlayerAsync("beta"));
            Assert.IsTrue(app.Language.Select("zh-CN", remember: true));
            var second = app.Controls.Profiles;
            second.Rebind("cancel.key", "F7");
            app.Controls.ApplyEdit(second);
            app.Controls.SavePreferences();
            oldLanguage!("en");
            oldBindings!(bindings.Save());
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, await app.SwitchPlayerAsync("alpha"));
            Assert.AreEqual("en", app.Language.Current);
            Assert.AreEqual(JsonUtility.ToJson(bindings.Save()), JsonUtility.ToJson(app.Controls.Profiles.Save()));
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, await app.SwitchPlayerAsync("beta"));
            Assert.AreEqual("zh-CN", app.Language.Current);
            Assert.AreEqual(JsonUtility.ToJson(second.Save()), JsonUtility.ToJson(app.Controls.Profiles.Save()));
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, await app.SwitchPlayerAsync("default"));
        });

        [UnityTest]
        public IEnumerator LanguageSwitchRefreshesVisibleTextAndPreservesTheMatch() => SwitchLanguage().ToCoroutine();

        private static async UniTask SwitchLanguage()
        {
            const string preference = "AiNative.Language.GridGame";
            bool saved = PlayerPrefs.HasKey(preference);
            string original = PlayerPrefs.GetString(preference);
            await SceneManager.LoadSceneAsync("GridGame");
            var menu = await GridSmokeInput.Window<GridMenu>();
            var app = Object.FindFirstObjectByType<GridUiApplication>();
            try
            {
                Assert.IsTrue(app.Language.BusinessReady);
                Assert.AreEqual(TextKeys.Single, menu.single.GetComponentInChildren<LocalizedLabel>().Key);
                app.Language.Select("zh-CN");
                var button = menu.single.transform.parent.Find("Language").GetComponent<Button>();
                Assert.AreEqual("English", button.GetComponentInChildren<Text>().text);
                await GridSmokeInput.PressAsync(button);
                Assert.AreEqual("Single player", menu.single.GetComponentInChildren<Text>().text);
                Assert.AreEqual("简体中文", button.GetComponentInChildren<Text>().text);
                Assert.AreEqual(AiNative.Save.SaveStatus.Success, await app.SwitchPlayerAsync("guest"));
                Assert.AreEqual(AiNative.Save.SaveStatus.Success, await app.SwitchPlayerAsync("default"));
                Assert.AreEqual("en", app.Language.Current);
                Assert.AreEqual(original, PlayerPrefs.GetString(preference));
                using (var restored = new GameLanguage("GridGame"))
                {
                    Assert.IsTrue(restored.Select("en"));
                    Assert.AreEqual("Retry", restored[TextKeys.StartupRetry]);
                    Assert.IsFalse(restored.Contains(TextKeys.Single));
                }
                string folder = Environment.GetEnvironmentVariable("AINATIVE_GRID_EVIDENCE");
                if (!string.IsNullOrEmpty(folder))
                { await GridSmokeInput.Screenshot(System.IO.Path.Combine(folder, "menu-en.png")); }
                await GridSmokeInput.PressAsync(menu.single);
                var hud = await GridSmokeInput.Window<GridHud>();
                var game = Object.FindFirstObjectByType<GridGameBootstrap>();
                await UniTask.WaitUntil(() => game.UIReady).Timeout(TimeSpan.FromSeconds(10));
                Assert.AreEqual("End turn", hud.EndTurn.GetComponentInChildren<Text>().text);
                var session = game.Session;
                long tick = session.Tick;
                Assert.False(app.Language.Select("unknown"));
                Assert.AreEqual("en", app.Language.Current);
                Assert.True(app.Language.Select("zh-CN"));
                Assert.AreEqual("结束回合", hud.EndTurn.GetComponentInChildren<Text>().text);
                Assert.AreSame(session, game.Session);
                Assert.AreEqual(tick, game.Session.Tick);
                await GridSmokeInput.PressAsync(hud.back);
                await GridSmokeInput.Window<GridMenu>();
            }
            finally
            {
                if (saved) { PlayerPrefs.SetString(preference, original); }
                else { PlayerPrefs.DeleteKey(preference); }
                PlayerPrefs.Save();
                app.Language.Select("zh-CN");
            }
        }

        [Test]
        public void CatalogRequiresMatchingPlayerPlatform()
        {
            var catalog = new AiNative.UnityCore.Assets.AssetCatalog { UnityVersion = Application.unityVersion };
            catalog.ValidatePlatform("StandaloneWindows64");
            Assert.Throws<AiNative.UnityCore.Assets.AssetException>(() => catalog.ValidatePlatform("StandaloneOSX"));
            catalog.Platform = "StandaloneOSX";
            catalog.ValidatePlatform("StandaloneOSX");
            Assert.Throws<AiNative.UnityCore.Assets.AssetException>(() => catalog.ValidatePlatform("StandaloneWindows64"));
        }

        [UnityTest]
        public IEnumerator BothModesStartFromMenuAndReleaseTheirWindows() => Run().ToCoroutine();

        private static async UniTask Run()
        {
            await SceneManager.LoadSceneAsync("GridGame");
            var menu = await GridSmokeInput.Window<GridMenu>();
            var app = Object.FindFirstObjectByType<GridUiApplication>();
            await GridSmokeInput.PressAsync(menu.single);
            var hud = await GridSmokeInput.Window<GridHud>();
            var game = Object.FindFirstObjectByType<GridGameBootstrap>();
            game.SecondsPerEvent = 0;
            game.HandlePointer(Camera.main.WorldToScreenPoint(Vector3.zero));
            game.HandlePointer(Camera.main.WorldToScreenPoint(Vector3.right));
            await UniTask.WaitUntil(() => game.Frames.Presented.Tick == 1).Timeout(TimeSpan.FromSeconds(10));
            await GridSmokeInput.PressAsync(hud.EndTurn);
            await UniTask.WaitUntil(() => game.Frames.Presented.Tick == 2).Timeout(TimeSpan.FromSeconds(10));
            await GridSmokeInput.PressAsync(hud.Restart);
            Assert.AreEqual(0, game.Session.Tick);
            await GridSmokeInput.PressAsync(hud.back);
            menu = await GridSmokeInput.Window<GridMenu>();
            Assert.IsTrue(hud == null);
            await GridSmokeInput.PressAsync(menu.online);
            var online = await GridSmokeInput.Window<GridRemoteView>();
            Assert.IsTrue(online.form.activeInHierarchy);
            app.Language.Select("zh-CN");
            online.port.text = "0";
            await GridSmokeInput.PressAsync(online.connect);
            StringAssert.Contains("有效端口", online.status.text);
            app.Language.Select("en");
            StringAssert.Contains("valid port", online.status.text);
            Assert.AreEqual("0", online.port.text);
            Assert.AreEqual("Paste room code", ((Text)online.code.placeholder).text);
            app.Language.Select("zh-CN");
            var pos = online.port.transform.TransformPoint(((RectTransform)online.port.transform).rect.center);
            Assert.IsTrue(app.BlocksPointer(RectTransformUtility.WorldToScreenPoint(null, pos)));
            await GridSmokeInput.PressAsync(online.back);
            await GridSmokeInput.Window<GridMenu>();
            Assert.IsTrue(online == null);
            Assert.AreEqual(1, app.UI.GetDiagnostics().WindowCount);
            Assert.AreEqual(1, Object.FindObjectsByType<EventSystem>(FindObjectsSortMode.None).Length);
        }
    }
}
