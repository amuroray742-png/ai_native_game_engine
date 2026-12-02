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

namespace AiNative.Examples.GridGame.PlayTests
{
    public sealed class GridMenuTests
    {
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
            online.port.text = "0";
            await GridSmokeInput.PressAsync(online.connect);
            StringAssert.Contains("有效端口", online.status.text);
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
