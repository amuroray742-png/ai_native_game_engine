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
        public IEnumerator LegacyPreferencesDistinguishInvalidMissingAndCorrectedValues()
        {
            yield return SceneManager.LoadSceneAsync("GridGame");
            yield return GridSmokeInput.Window<GridMenu>().ToCoroutine();
            var app = Object.FindFirstObjectByType<GridUiApplication>();
            const string keys = "GridGame.input.v1", locale = "AiNative.Language.GridGame";
            string previous = PlayerPrefs.HasKey(keys) ? PlayerPrefs.GetString(keys) : null;
            string language = PlayerPrefs.HasKey(locale) ? PlayerPrefs.GetString(locale) : null;
            string active = JsonUtility.ToJson(app.Controls.Profiles.Save());
            try
            {
                PlayerPrefs.SetString(keys, "broken");
                PlayerPrefs.SetString(locale, "unsupported-locale");
                Assert.IsFalse(app.Controls.TryReadLegacy(out _));
                Assert.IsFalse(app.Language.TryReadLegacy(out _));
                Assert.AreEqual(active, JsonUtility.ToJson(app.Controls.Profiles.Save()));
                PlayerPrefs.DeleteKey(keys);
                PlayerPrefs.DeleteKey(locale);
                Assert.IsTrue(app.Controls.TryReadLegacy(out var missing));
                Assert.IsNull(missing);
                Assert.IsTrue(app.Language.TryReadLegacy(out var absent));
                Assert.IsNull(absent);
                PlayerPrefs.SetString(keys, active);
                PlayerPrefs.SetString(locale, app.Language.Current);
                Assert.IsTrue(app.Controls.TryReadLegacy(out var restored));
                Assert.IsNotNull(restored);
                Assert.IsTrue(app.Language.TryReadLegacy(out var current));
                Assert.AreEqual(app.Language.Current, current);
            }
            finally
            {
                if (previous == null) { PlayerPrefs.DeleteKey(keys); } else { PlayerPrefs.SetString(keys, previous); }
                if (language == null) { PlayerPrefs.DeleteKey(locale); } else { PlayerPrefs.SetString(locale, language); }
            }
        }

        [UnityTest]
        public IEnumerator MenuSavesContinuesAndSwitchesRealProfiles() => SaveAndContinue().ToCoroutine();

        private static async UniTask SaveAndContinue()
        {
            await SceneManager.LoadSceneAsync("GridGame");
            var menu = await GridSmokeInput.Window<GridMenu>();
            var app = Object.FindFirstObjectByType<GridUiApplication>();
            var first = app.Player;
            string language = app.Language.Current;
            string bindings = JsonUtility.ToJson(app.Controls.Profiles.Save());
            Assert.AreNotEqual(AiNative.Save.SaveStatus.Success, await app.SwitchPlayerAsync("bad@id"));
            Assert.AreSame(first, app.Player);
            Assert.AreEqual(language, app.Language.Current);
            Assert.AreEqual(bindings, JsonUtility.ToJson(app.Controls.Profiles.Save()));
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, await app.SwitchPlayerAsync("default"));
            await GridSmokeInput.PressAsync(menu.Profiles);
            await UniTask.WaitUntil(() => !app.Switching).Timeout(TimeSpan.FromSeconds(15));
            Assert.AreEqual("guest", app.Player.Image.ProfileId);
            await GridSmokeInput.PressAsync(menu.single);
            var hud = await GridSmokeInput.Window<GridHud>();
            var board = Object.FindFirstObjectByType<GridGameBootstrap>();
            board.SecondsPerEvent = 0;
            await GridSmokeInput.PressAsync(hud.EndTurn);
            await UniTask.WaitUntil(() => board.Frames.Presented.Tick == 1).Timeout(TimeSpan.FromSeconds(5));
            await GridSmokeInput.PressAsync(hud.Save);
            await UniTask.WaitUntil(() => !board.SaveBusy).Timeout(TimeSpan.FromSeconds(15));
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, board.TurnStatus);
            Assert.AreEqual("manual", app.Player.ContinuePoint.Id);
            await GridSmokeInput.PressAsync(hud.EndTurn);
            await UniTask.WaitUntil(() => board.Frames.Presented.Tick == 2).Timeout(TimeSpan.FromSeconds(5));
            await GridSmokeInput.PressAsync(hud.back);
            menu = await GridSmokeInput.Window<GridMenu>();
            StringAssert.StartsWith("auto", app.Player.ContinuePoint.Id);
            await GridSmokeInput.PressAsync(menu.Continue);
            hud = await GridSmokeInput.Window<GridHud>();
            board = Object.FindFirstObjectByType<GridGameBootstrap>();
            Assert.AreEqual(2, board.Session.Tick);
            await GridSmokeInput.PressAsync(hud.Load);
            await UniTask.WaitUntil(() => !board.SaveBusy).Timeout(TimeSpan.FromSeconds(15));
            Assert.AreEqual(1, board.Session.Tick);
            await GridSmokeInput.PressAsync(hud.EndTurn);
            await UniTask.WaitUntil(() => board.Frames.Presented.Tick == 2).Timeout(TimeSpan.FromSeconds(5));
            await GridSmokeInput.PressAsync(hud.back);
            menu = await GridSmokeInput.Window<GridMenu>();
            await GridSmokeInput.PressAsync(menu.Profiles);
            await UniTask.WaitUntil(() => !app.Switching).Timeout(TimeSpan.FromSeconds(15));
            Assert.AreEqual("default", app.Player.Image.ProfileId);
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
            game.RequestSave();
            await UniTask.WaitUntil(() => game.Frames.Presented.Tick == 1).Timeout(TimeSpan.FromSeconds(10));
            Assert.IsFalse(game.SaveBusy && hud.EndTurn.IsInteractable(), "Busy HUD accepted a turn it would drop.");
            await GridSmokeInput.PressAsync(hud.EndTurn);
            await UniTask.WaitUntil(() => game.Frames.Presented.Tick == 2).Timeout(TimeSpan.FromSeconds(10));
            await GridSmokeInput.PressAsync(hud.Restart);
            await UniTask.WaitUntil(() => !game.SaveBusy).Timeout(TimeSpan.FromSeconds(10));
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
