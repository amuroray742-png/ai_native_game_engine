#nullable enable
using System;
using System.Collections;
using System.IO;
using System.Linq;
using AiNative.Hosting;
using AiNative.Physics;
using AiNative.Physics.Jolt;
using UnityEngine;
using UnityEngine.Rendering;

namespace AiNative.Examples.PhysicsPlay
{
    public sealed class PhysicsPlayerSmoke : MonoBehaviour
    {
        [Serializable]
        private sealed class Result
        {
            public bool success;
            public string message = "";
            public long restoredTick;
            public int restoredBodies;
            public uint worldsAfterDisconnect;
        }

        private double _nextSeconds;

        private IEnumerator Start()
        {
            string? resultPath = Argument("-playerSmokeResult");
            if (resultPath == null) { yield break; }
            DontDestroyOnLoad(gameObject);
            var result = new Result();
            var run = Verify(result, resultPath);
            while (true)
            {
                bool more;
                object? current = null;
                try
                {
                    more = run.MoveNext();
                    if (more) { current = run.Current; }
                }
                catch (Exception error)
                {
                    result.message = error.ToString();
                    Debug.LogException(error);
                    var scene = FindFirstObjectByType<SandboxScene>();
                    if (scene != null) { scene.enabled = false; }
                    break;
                }
                if (!more) { result.success = true; break; }
                yield return current;
            }
            File.WriteAllText(resultPath, JsonUtility.ToJson(result));
            Application.Quit(result.success ? 0 : 1);
        }

        private IEnumerator Verify(Result result, string resultPath)
        {
            var scene = FindFirstObjectByType<SandboxScene>();
            Check(scene != null, "PhysicsSandbox host is missing.");
            scene!.FrameSeconds = () => { double value = _nextSeconds; _nextSeconds = 0; return value; };
            float deadline = Time.realtimeSinceStartup + 45;
            while (!scene.Ready && scene.StartupError == null && Time.realtimeSinceStartup < deadline) { yield return null; }
            Check(scene.Ready, "Sandbox presentation failed to start: " + scene.StartupError);
            var hud = FindFirstObjectByType<SandboxHud>();
            Check(hud != null && scene.ApplicationHost.Diagnostics.Bundles.Count > 0, "Bundled HUD is missing.");
            hud!.pause.onClick.Invoke();
            Check(scene.Paused, "HUD pause button is disconnected.");
            Check(scene.Session.Tick == 0 && JoltWorldFactory.ActiveWorldCount == 1,
                "Initial physical world is invalid.");
            hud.sphere.onClick.Invoke();
            hud.box.onClick.Invoke();
            Check(scene.Session.Pending == 2, "Paused inputs were not queued.");
            bool saveRejected = false;
            try { scene.Save(); }
            catch (ProtocolException error) when (error.Code == "PendingCommands") { saveRejected = true; }
            Check(saveRejected, "Save accepted pending inputs.");

            scene.Paused = false;
            _nextSeconds = 1d / 60d;
            for (int frame = 0; scene.Session.Tick != 1 && frame < 300; frame++) { yield return null; }
            Check(scene.Session.Tick == 1 && scene.Session.Processed == 2, "First physical Tick did not consume both inputs.");
            scene.Paused = true;
            Check(scene.Display.Count == 9, "Spawned bodies are not visible.");
            string saveFile = Path.ChangeExtension(resultPath, ".snapshot.json");
            scene.SavePath = saveFile;
            hud.save.onClick.Invoke();
            Check(File.Exists(saveFile), "The HUD did not write the save slot.");

            hud.Target.text = "8";
            hud.remove.onClick.Invoke();
            scene.Paused = false;
            _nextSeconds = 1d / 60d;
            for (int frame = 0; scene.Session.Tick != 2 && frame < 300; frame++) { yield return null; }
            Check(scene.Session.Tick == 2 && scene.Display.Count == 8, "Remove did not reach the scene.");
            hud.load.onClick.Invoke();
            Check(scene.Paused && scene.Session.Tick == 1 && scene.Frames.Current.Tick == 1,
                "Restore did not return to the saved Tick.");
            Check(scene.Display.Count == 9 && JoltWorldFactory.ActiveWorldCount == 1,
                "Restore did not rebuild exactly one physical world.");
            Check(scene.Frames.Current.State.Select(body => body.Id).SequenceEqual(new ulong[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }),
                "Restored body identities differ.");
            result.restoredTick = scene.Session.Tick;
            result.restoredBodies = scene.Display.Count;
            string screenshot = Path.ChangeExtension(resultPath, ".png");
            CheckArenaFraming(scene.Display.ArenaFloor!.Value, (RectTransform)hud.Target.transform.parent);
            CaptureScene(screenshot);
            hud.restart.onClick.Invoke();
            Check(scene.Session.Tick == 0 && !scene.Paused && scene.Display.Count == 7,
                "New world did not restore the initial presentation.");

            var app = scene.ApplicationHost;
            hud.menu.onClick.Invoke();
            deadline = Time.realtimeSinceStartup + 30;
            while (FindFirstObjectByType<SandboxFrontView>() == null && Time.realtimeSinceStartup < deadline) { yield return null; }
            Check(FindFirstObjectByType<SandboxFrontView>() != null, "Single player did not return to the menu.");
            result.worldsAfterDisconnect = JoltWorldFactory.ActiveWorldCount;
            Check(result.worldsAfterDisconnect == 0, "Jolt world remained after returning to menu.");
            var menu = FindFirstObjectByType<SandboxFrontend>();
            menu.enabled = false;
            while (!app.Idle && Time.realtimeSinceStartup < deadline) { yield return null; }
            var diagnostics = app.Diagnostics;
            Check(app.Idle && diagnostics.Bundles.Count == 0 && diagnostics.Resources.Count == 0 &&
                diagnostics.PendingOperations == 0 && diagnostics.Errors.Count == 0, "Presentation resources remain after disconnect.");
            result.message = "Physics Player pause, input, save, restore, screenshot and cleanup passed.";
        }

        internal static void CheckArenaFraming(Bounds floor, RectTransform panel)
        {
            var camera = Camera.main;
            var edge = RectTransformUtility.WorldToScreenPoint(null, panel.TransformPoint(panel.rect.max));
            foreach (var x in new[] { floor.min.x, floor.max.x })
            {
                foreach (var z in new[] { floor.min.z, floor.max.z })
                {
                    var corner = camera.WorldToScreenPoint(new Vector3(x, floor.max.y, z));
                    Check(corner.z > 0 && corner.x > edge.x + 2 && corner.x < Screen.width - 2 &&
                        corner.y > 2 && corner.y < Screen.height - 2, $"Arena corner {corner} outside the play area.");
                }
            }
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

        internal static string? Argument(string name)
        {
            string[] args = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
    }
}
