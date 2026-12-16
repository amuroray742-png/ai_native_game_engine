#if UNITY_EDITOR || AINATIVE_ACCEPTANCE
#nullable enable
using System;
using System.IO;
using System.Linq;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.Rendering;
using AiNative.Unity.Localization;

namespace AiNative.Examples.GridGame.Play
{
    public sealed class GridPlayerSmoke : MonoBehaviour
    {
        [Serializable]
        private sealed class Result
        {
            public bool success;
            public string message = "";
            public int completedTick;
            public bool returnedToMenuAfterWin;
            public int bundlesAfterDisconnect;
            public int scopesAfterClose;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Attach()
        {
            if (Argument("-playerSmokeResult") == null) { return; }
            var root = new GameObject("Grid Player Acceptance");
            DontDestroyOnLoad(root);
            root.AddComponent<GridPlayerSmoke>();
        }

        private async UniTaskVoid Start()
        {
            string? resultPath = Argument("-playerSmokeResult");
            if (resultPath == null) { return; }
            var result = new Result();
            if (Argument("-languageProbe") is string step)
            {
                try { await CheckLanguage(step, resultPath); result.success = true; }
                catch (Exception error) { result.message = error.ToString(); Debug.LogException(error); }
                File.WriteAllText(resultPath, JsonUtility.ToJson(result));
                Application.Quit(result.success ? 0 : 1);
                return;
            }
            GridGameBootstrap? game = null;
            try
            {
                var menu = await GridSmokeInput.Window<GridMenu>();
                if (!Application.isBatchMode)
                { await GridSmokeInput.Screenshot(Path.Combine(Path.GetDirectoryName(resultPath), "menu.png")); }
                await GridSmokeInput.PressAsync(menu.single);
                await GridSmokeInput.Window<GridHud>();
                game = FindFirstObjectByType<GridGameBootstrap>();
                Check(game != null, "GridGame host is missing.");
                game!.SecondsPerEvent = 0;
                for (int frame = 0; !game.UIReady && game.UIError == null && frame < 600; frame++)
                { await UniTask.NextFrame(); }
                Check(game.UIError == null && game.UIReady, "Grid HUD did not load: " + game.UIError);
                Check(game.Session.Tick == 0, "Initial tick is not zero.");
                var app = game.UiApplication;
                Check(app.UI.TryGet<GridHud>(out var hud, out _), "Grid HUD was not registered.");
                Check(app.Assets.GetDiagnostics().Bundles.Count > 0, "Grid HUD did not load a Bundle.");

                void Tile(int x, int y) => game.HandlePointer(Camera.main.WorldToScreenPoint(new Vector3(x, y)));
                Tile(0, 0);
                Tile(1, 0);
                await Presented(game, 1);
                Tile(2, 0);
                await Presented(game, 2);
                Check(game.Frames.Presented.State.Units.Single(unit => unit.Id == 2).Health == 2,
                    "Attack did not reduce enemy health.");
                string screenshot = Path.ChangeExtension(resultPath, ".png");
                if (Application.isBatchMode) { CaptureScene(screenshot); }
                else { await GridSmokeInput.Screenshot(screenshot); }

                hud!.EndTurn.onClick.Invoke();
                await Presented(game, 3);
                Tile(2, 0);
                Tile(1, 0);
                await Presented(game, 4);
                await GridSmokeInput.PressAsync(hud.EndTurn);
                await Presented(game, 5);
                Tile(1, 0);
                Tile(2, 0);
                await Presented(game, 6);
                result.completedTick = (int)game.Session.Tick;
                Check(game.Frames.Presented.State.Winner == AiNative.GridGame.Side.A &&
                    hud.GetComponentsInChildren<UnityEngine.UI.Text>().Any(label => label.text == TextKeys.Winner(app.Language, "A")),
                    "The final board did not show the winner.");
                float resultShown = Time.realtimeSinceStartup;
                menu = await GridSmokeInput.Window<GridMenu>();
                Check(Time.realtimeSinceStartup - resultShown >= GridUiApplication.ResultDisplaySeconds - 0.2f,
                    "The menu opened before the result could be read.");
                result.returnedToMenuAfterWin = true;
                await GridSmokeInput.PressAsync(menu.single);
                hud = await GridSmokeInput.Window<GridHud>();
                game = FindFirstObjectByType<GridGameBootstrap>();
                Check(game.UIReady && game.Session.Tick == 0, "The finished game survived the return to the menu.");
                await GridSmokeInput.PressAsync(hud.EndTurn);
                await Presented(game, 1);
                hud.Restart.onClick.Invoke();
                await UniTask.WaitUntil(() => !game.SaveBusy).Timeout(TimeSpan.FromSeconds(10));
                Check(game.Session.Tick == 0, "Restart did not create a fresh match.");
                await GridSmokeInput.PressAsync(hud.back);
                menu = await GridSmokeInput.Window<GridMenu>();
                await GridSmokeInput.PressAsync(menu.single);
                await GridSmokeInput.Window<GridHud>();
                game = FindFirstObjectByType<GridGameBootstrap>();
                Check(game.UIReady && game.Session.Tick == 0, "Returning from menu retained an old match.");
                game.enabled = false;
                for (int frame = 0; !app.Idle && frame < 600; frame++) { await UniTask.NextFrame(); }
                Check(app.Idle && app.LastError == null, "Grid HUD cleanup did not settle.");
                Check(app.UI.GetDiagnostics().WindowCount == 0, "Grid HUD remained after disconnect.");
                result.bundlesAfterDisconnect = app.Assets.GetDiagnostics().Bundles.Count;
                Check(result.bundlesAfterDisconnect == 0, "Grid HUD Bundle remained after disconnect.");
                await app.Core.CloseAsync();
                result.scopesAfterClose = app.Assets.GetDiagnostics().Scopes.Count;
                Check(result.scopesAfterClose == 0, "Grid application scope remained after close.");
                result.success = true;
                result.message = "Single-player win, automatic menu return, new match, restart and cleanup passed.";
            }
            catch (Exception error)
            {
                result.message = error.ToString();
                Debug.LogException(error);
                if (game != null)
                {
                    game.enabled = false;
                    var app = game.UiApplication;
                    for (int frame = 0; !app.Idle && frame < 600; frame++) { await UniTask.NextFrame(); }
                    try { await app.Core.CloseAsync(); }
                    catch (Exception cleanup) { Debug.LogException(cleanup); }
                }
            }
            File.WriteAllText(resultPath, JsonUtility.ToJson(result));
            Application.Quit(result.success ? 0 : 1);
        }

        private static async UniTask CheckLanguage(string step, string output)
        {
            const string preference = "AiNative.Language.GridGame.Acceptance";
            await UniTask.WaitUntil(() => FindFirstObjectByType<GridUiApplication>() != null)
                .Timeout(TimeSpan.FromSeconds(20));
            var app = FindFirstObjectByType<GridUiApplication>();
            var language = app.Language;
            if (step == "offline")
            {
                await UniTask.WaitUntil(() => app.LastError != null).Timeout(TimeSpan.FromSeconds(30));
                var window = app.GetComponent<StartupWindow>();
                Check(!language.BusinessReady && !language.Contains(TextKeys.Single), "Business content available offline");
                language.Select("zh-CN");
                Check(window.RetryText == "重试", "Missing built-in Chinese");
                await CheckStartupImage(Path.ChangeExtension(output, "zh.png"));
                language.Select("en", remember: true);
                Check(window.RetryText == "Retry", "Missing built-in English");
                await CheckStartupImage(Path.ChangeExtension(output, "png"));
                File.WriteAllText(output + ".waiting", window.Message);
                await UniTask.WaitUntil(() => File.Exists(output + ".resume")).Timeout(TimeSpan.FromSeconds(30));
                window.Retry();
            }
            var menu = await GridSmokeInput.Window<GridMenu>();
            Check(language.BusinessReady && language.Current == "en", "Language did not survive retry or restart");
            var label = menu.single.GetComponentInChildren<UnityEngine.UI.Text>();
            Check(label.text == "Single player", "Business text missing");
            language.Select("zh-CN");
            Check(label.text == "单机游戏", "Visible button did not change");
            if (step == "restart")
            {
                await GridSmokeInput.Screenshot(Path.ChangeExtension(output, "png"));
                PlayerPrefs.DeleteKey(preference);
                PlayerPrefs.Save();
            }
        }

        private static async UniTask CheckStartupImage(string path)
        {
            await GridSmokeInput.Screenshot(path);
            var image = new Texture2D(2, 2);
            try
            {
                Check(image.LoadImage(File.ReadAllBytes(path)), "Cannot decode startup screenshot");
                bool HasText(int y) => image.GetPixels(0, y, image.width, 40)
                    .Count(p => p.r > .75f && p.g > .75f && p.b > .75f) > 35;
                Check(HasText(image.height / 2 + 10), "No startup message pixels");
                Check(HasText(image.height / 2 - 109), "No retry pixels");
            }
            finally { Destroy(image); }
        }

        private static async UniTask Presented(GridGameBootstrap game, long tick)
        {
            // 批处理可能在回合动画结束前跑完大量帧，因此按实际经过时间限制等待。
            const double timeoutSeconds = 5;
            double deadline = Time.realtimeSinceStartupAsDouble + timeoutSeconds;
            while (game.Frames.Presented.Tick < tick && Time.realtimeSinceStartupAsDouble < deadline)
            {
                await UniTask.NextFrame();
            }
            long simulationTick = game.Session.Tick;
            long presentedTick = game.Frames.Presented.Tick;
            Check(simulationTick == tick && presentedTick == tick,
                $"Expected Grid tick {tick}, simulation reached {simulationTick}, presentation reached {presentedTick}.");
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) { throw new InvalidOperationException(message); }
        }

        private static void CaptureScene(string path)
        {
            var camera = Camera.main;
            if (camera == null) { throw new InvalidOperationException("Main camera is missing."); }
            var target = RenderTexture.GetTemporary(640, 360, 24);
            var previous = RenderTexture.active;
            var pixels = new Texture2D(640, 360, TextureFormat.RGB24, false);
            try
            {
                camera.targetTexture = target;
                RenderPipeline.SubmitRenderRequest(camera, new RenderPipeline.StandardRequest { destination = target });
                RenderTexture.active = target;
                pixels.ReadPixels(new Rect(0, 0, 640, 360), 0, 0);
                pixels.Apply();
                File.WriteAllBytes(path, pixels.EncodeToPNG());
            }
            finally
            {
                camera.targetTexture = null;
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(target);
                Destroy(pixels);
            }
        }

        private static string? Argument(string name)
        {
            string[] args = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
    }
}
#endif
