#if UNITY_EDITOR || AINATIVE_ACCEPTANCE
#nullable enable
using System;
using AiNative.Unity.Multiplayer.Acceptance;
using Cysharp.Threading.Tasks;
using System.IO;
using System.Linq;
using AiNative.Physics.Jolt;
using UnityEngine;
using UnityEngine.Rendering;

namespace AiNative.Examples.PhysicsPlay
{
    internal sealed class ArenaPlayerSmoke : MonoBehaviour
    {
        [Serializable]
        private sealed class Result
        {
            public bool success;
            public string message = "";
            public long tick;
            public int players, neutrals;
            public uint worldsAfterDisconnect;
            public int snapshotBytes;
            public double captureMilliseconds;
            public double restoreMilliseconds;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void StartDriver()
        {
            if (Argument("-playerSmokeResult") != null)
            { new GameObject("Single match acceptance").AddComponent<ArenaPlayerSmoke>(); }
        }

        internal static string? Argument(string name)
        {
            string[] args = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }

        private void Start() => Run().Forget(Debug.LogException);

        private async UniTask Run()
        {
            string path = Argument("-playerSmokeResult")!;
            var result = new Result();
            try
            {
                await Play(result, path);
                result.success = true;
            }
            catch (Exception error) { result.message = error.ToString(); Debug.LogException(error); }
            File.WriteAllText(path, JsonUtility.ToJson(result));
            Application.Quit(result.success ? 0 : 1);
        }

        private static async UniTask Play(Result result, string path)
        {
            await TwoClientRun.WaitUntilAsync(() => FindFirstObjectByType<SandboxFrontView>() != null, "offline menu", 45);
            var view = FindFirstObjectByType<SandboxFrontView>();
            var front = FindFirstObjectByType<SandboxFrontend>();
            var language = FindFirstObjectByType<SandboxApplication>().Language;
            string previous = language.Current;
            Check(language.BusinessReady && language.Select("en") &&
                view.single.GetComponentInChildren<UnityEngine.UI.Text>().text == "Single player", "English menu missing");
            Check(language.Select("zh-CN") && view.single.GetComponentInChildren<UnityEngine.UI.Text>().text == "单机游戏",
                "Chinese menu missing");
            language.Select(previous);
            await ArenaSmokeUi.Click(view.single);
            var local = front.Local!;
            result.players = local.Seats.Count;
            Check(view.arena.activeInHierarchy && !front.OnlineMode && result.players == 4 &&
                local.Seats.All(p => p.Lives == 5), "Single-player menu did not start a four-seat match.");
            await ArenaSmokeUi.Click(view.arenaJump);
            await TwoClientRun.WaitUntilAsync(() => local.Seats[0].NextJumpTick > 0, "offline jump", 10);
            Check(local.Seats[0].NextJumpTick > local.State.Tick, "Player jump was not applied.");
            await TwoClientRun.WaitUntilAsync(() => local.State.Tick >= 300, "offline first drop", 45);
            result.tick = local.State.Tick;
            result.neutrals = local.State.Bodies.Count(p => p.Dynamic) - local.Seats.Count(p => p.Lives > 0);
            Check(result.neutrals > 0 && result.neutrals <= 12, "First neutral drop missing.");
            Check(local.State.Players.Skip(1).Any(p => p.StickX != 0 || p.StickZ != 0), "Computer opponents did not steer.");
            var camera = Camera.main;
            var floor = front.ArenaFloor!.Value;
            var header = (RectTransform)view.arenaStatus.transform.parent;
            float top = RectTransformUtility.WorldToScreenPoint(null, header.TransformPoint(header.rect.min)).y;
            foreach (float x in new[] {floor.min.x, floor.max.x})
            foreach (float z in new[] {floor.min.z, floor.max.z})
            {
                var point = camera.WorldToScreenPoint(new Vector3(x, floor.max.y, z));
                Check(point.z > 0 && point.x >= 0 && point.x <= Screen.width && point.y >= 0 && point.y < top,
                    "Court corner outside play area: " + point);
            }
            Capture(camera, Path.ChangeExtension(path, ".png"));
            await ArenaSmokeUi.Click(view.Save);
            await TwoClientRun.WaitUntilAsync(() => !front.SaveBusy && front.PublishedTick.HasValue, "manual save", 25);
            long saved = front.PublishedTick!.Value;
            result.snapshotBytes = front.SnapshotBytes;
            result.captureMilliseconds = front.CaptureMilliseconds;
            Check(result.snapshotBytes > 0, "Empty arena snapshot");
            await ArenaSmokeUi.Click(view.arenaLeave);
            await ArenaSmokeUi.Click(view.confirm);
            await TwoClientRun.WaitUntilAsync(() => view.menu.activeInHierarchy, "leave after save", 25);
            result.worldsAfterDisconnect = JoltWorldFactory.ActiveWorldCount;
            Check(result.worldsAfterDisconnect == 0 && view.menu.activeInHierarchy, "World not released on exit.");
            await ArenaSmokeUi.Click(view.Manual);
            var restore = System.Diagnostics.Stopwatch.StartNew();
            await TwoClientRun.WaitUntilAsync(() => front.Local != null && !front.Loading, "restore", 25);
            result.restoreMilliseconds = restore.Elapsed.TotalMilliseconds;
            Check(front.Local!.Seed == local.Seed && front.Local.State.Tick >= saved,
                "Manual save did not restore the same match.");
            await ArenaSmokeUi.Click(view.arenaLeave);
            await ArenaSmokeUi.Click(view.confirm);
            await TwoClientRun.WaitUntilAsync(() => view.menu.activeInHierarchy, "release restored match", 25);
            Check(JoltWorldFactory.ActiveWorldCount == 0, "Restored world not released.");
            await ArenaSmokeUi.Click(view.single);
            Check(front.Local!.State.Tick == 0 && front.Local.Seats.All(p => p.Lives == 5), "Fresh match did not reset.");
            await ArenaSmokeUi.Click(view.arenaLeave);
            await ArenaSmokeUi.Click(view.confirm);
            await TwoClientRun.WaitUntilAsync(() => view.menu.activeInHierarchy, "release fresh match", 25);
            result.message = "Offline match, computer seats, jump, neutral drop, framing, save, restore and re-entry passed.";
        }

        private static void Check(bool ok, string message)
        {
            if (!ok) { throw new InvalidOperationException(message); }
        }

        private static void Capture(Camera camera, string path)
        {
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
    }
}
#endif
