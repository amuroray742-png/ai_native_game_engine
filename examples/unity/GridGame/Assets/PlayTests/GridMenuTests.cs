using System;
using System.Collections;
using System.IO;
using AiNative.Hosting;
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
        public IEnumerator WinnerRestartSavesBeforeReset() => FinishMatch(true, false).ToCoroutine();

        [UnityTest]
        public IEnumerator WinnerAutoReturnSavesBeforeLeaving() => FinishMatch(false, false).ToCoroutine();

        [UnityTest]
        public IEnumerator WinnerFailedRestartRetainsBoardUntilRetry() => FinishMatch(true, true).ToCoroutine();

        private static async UniTask FinishMatch(bool restart, bool lockProfile)
        {
            await SceneManager.LoadSceneAsync("GridGame");
            var menu = await GridSmokeInput.Window<GridMenu>();
            var app = Object.FindFirstObjectByType<GridUiApplication>();
            string id = "winner-" + Guid.NewGuid().ToString("N");
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, await app.SwitchPlayerAsync(id));
            await GridSmokeInput.PressAsync(menu.single);
            var hud = await GridSmokeInput.Window<GridHud>();
            var game = Object.FindFirstObjectByType<GridGameBootstrap>();
            await UniTask.WaitUntil(() => game.UIReady).Timeout(TimeSpan.FromSeconds(10));
            game.SecondsPerEvent = 0;
            var commands = JsonData.Parse(File.ReadAllBytes(Path.Combine(Application.streamingAssetsPath, "grid.commands.json")));
            foreach (var step in commands.GetProperty("operations").EnumerateArray())
            {
                if (step.GetProperty("op").GetString() == "advance") { game.Advance(); }
                else { game.Submit(game.Module.DecodePlayCommand(step.GetProperty("command"))); }
            }
            await UniTask.WaitUntil(() => game.Frames.PendingCount == 0).Timeout(TimeSpan.FromSeconds(8));
            Assert.IsTrue(game.Frames.Presented.State.Winner.HasValue);
            Assert.IsTrue(game.Unsaved);
            var player = app.Player;
            var original = player.Image.CommitId;
            if (lockProfile)
            {
                string lease = Path.Combine(Application.persistentDataPath, "saves-dev", "grid-game-tests", "profile-" + id, "lease");
                using (File.Open(lease, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    await GridSmokeInput.PressAsync(hud.Restart);
                    await UniTask.WaitUntil(() => !game.SaveBusy).Timeout(TimeSpan.FromSeconds(8));
                    await UniTask.Delay(TimeSpan.FromSeconds(GridUiApplication.ResultDisplaySeconds + .2f), ignoreTimeScale: true);
                    Assert.IsTrue(game != null && game.ExitBlocked && game.Unsaved && game.SaveFailed);
                    Assert.AreEqual(8, game.Session.Tick);
                    Assert.AreEqual(original, player.Image.CommitId);
                }
            }
            if (restart)
            {
                await GridSmokeInput.PressAsync(hud.Restart);
                await UniTask.WaitUntil(() => !game.SaveBusy).Timeout(TimeSpan.FromSeconds(8));
                Assert.AreEqual(0, game.Session.Tick);
                await GridSmokeInput.PressAsync(hud.back);
            }
            await GridSmokeInput.Window<GridMenu>();
            Assert.AreNotEqual(original, player.Image.CommitId);
            Assert.AreEqual(1, player.ListPoints().Count);
            Assert.AreEqual("Tick 8", player.ListPoints()[0].Text);
            Assert.AreEqual(player.ListPoints()[0].Point.Prefix, player.ContinuePoint.Prefix);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, await app.SwitchPlayerAsync("default"));
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, await app.SwitchPlayerAsync(id));
            Assert.AreEqual(player.Image.CommitId, app.Player.Image.CommitId);
            Assert.AreEqual("Tick 8", app.Player.ListPoints()[0].Text);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, await app.SwitchPlayerAsync("default"));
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
