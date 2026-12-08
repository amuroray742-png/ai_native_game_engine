using System.Collections;
using System.Collections.Generic;
using AiNative.Examples.PhysicsPlay;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace AiNative.Examples.PhysicsPlayTests
{
    public sealed class SandboxHudTests
    {
        internal static void Click(string name)
        {
            var button = GameObject.Find(name).GetComponent<Button>();
            var rect = (RectTransform)button.transform;
            var pointer = new PointerEventData(EventSystem.current) {
                position = RectTransformUtility.WorldToScreenPoint(null, rect.TransformPoint(rect.rect.center)),
                button = PointerEventData.InputButton.Left
            };
            var hits = new List<RaycastResult>();
            EventSystem.current.RaycastAll(pointer, hits);
            Assert.IsNotEmpty(hits);
            Assert.AreSame(button.gameObject, ExecuteEvents.GetEventHandler<IPointerClickHandler>(hits[0].gameObject));
            ExecuteEvents.Execute(button.gameObject, pointer, ExecuteEvents.pointerClickHandler);
        }

        internal static IEnumerator WaitForWorld(SandboxScene scene)
        {
            float deadline = Time.realtimeSinceStartup + 30;
            while (!scene.Ready && scene.StartupError == null && Time.realtimeSinceStartup < deadline) { yield return null; }
            Assert.IsNull(scene.StartupError);
            Assert.True(scene.Ready, "Timed out waiting for bundled presentation");
        }

        [UnityTest]
        public IEnumerator SceneResourcesAndCommandsAreRevokedAcrossRapidReconnect()
        {
            yield return SceneManager.LoadSceneAsync("PhysicsSandboxSingle");
            var scene = Object.FindFirstObjectByType<SandboxScene>();
            scene.FrameSeconds = () => 0;
            yield return WaitForWorld(scene);
            var app = scene.ApplicationHost;
            var body = scene.Display.Body(2);
            Assert.IsNull(body.GetComponent<Collider>());
            Assert.IsNull(body.GetComponent<Rigidbody>());
            Assert.Greater(app.Diagnostics.Bundles.Count, 0);
            var click = GameObject.Find("Spawn sphere").GetComponent<Button>().onClick;
            scene.enabled = false;
            scene.enabled = true;
            scene.enabled = false;
            scene.enabled = true;
            yield return WaitForWorld(scene);
            click.Invoke();
            Assert.AreEqual(0, scene.Session.Pending);
            Assert.AreEqual(1, Object.FindObjectsByType<SandboxHud>(FindObjectsSortMode.None).Length);
            Assert.AreEqual(1, Object.FindObjectsByType<EventSystem>(FindObjectsSortMode.None).Length);
            scene.enabled = false;
            float deadline = Time.realtimeSinceStartup + 30;
            while (!app.Idle && Time.realtimeSinceStartup < deadline) { yield return null; }
            Assert.True(app.Idle);
            var diagnostics = app.Diagnostics;
            Assert.Zero(diagnostics.Bundles.Count);
            Assert.Zero(diagnostics.Resources.Count);
            Assert.Zero(diagnostics.PendingOperations);
            Assert.Zero(diagnostics.Errors.Count);
        }

        [UnityTest]
        public IEnumerator ClickSelectsVisibleBodiesWithoutSubmittingAndIgnoresTheHud()
        {
            yield return SceneManager.LoadSceneAsync("PhysicsSandboxSingle");
            var scene = Object.FindFirstObjectByType<SandboxScene>();
            scene.FrameSeconds = () => 0;
            yield return WaitForWorld(scene);
            scene.Restart();
            yield return null;
            var ball = scene.Display.Body(2).transform;
            Vector2 point = Camera.main.WorldToScreenPoint(ball.position);
            var hud = Object.FindFirstObjectByType<SandboxHud>();
            hud.Target.text = "8";
            scene.HandlePointer(point);
            Assert.AreEqual("2", hud.Target.text);
            Assert.Zero(scene.Session.Pending);
            var button = (RectTransform)GameObject.Find("Pause").transform;
            Vector2 ui = RectTransformUtility.WorldToScreenPoint(null, button.TransformPoint(button.rect.center));
            var ray = Camera.main.ScreenPointToRay(ui);
            ball.position = ray.GetPoint(10);
            Assert.True(scene.Display.TryPick(ray, out ulong id));
            Assert.AreEqual(2UL, id);
            hud.Target.text = "9";
            scene.HandlePointer(ui);
            Assert.AreEqual("9", hud.Target.text);
            Assert.Zero(scene.Session.Pending);
            var floor = scene.Display.Body(1).transform;
            Assert.False(scene.Display.TryPick(new Ray(floor.position + new Vector3(3, 6, 0), Vector3.down), out _));
            scene.HandlePointer(Camera.main.WorldToScreenPoint(floor.position + new Vector3(3, 0, 0)));
            Assert.AreEqual("9", hud.Target.text);
            scene.Spawn(AiNative.Physics.ShapeKind.Box);
            double dt = 1d / 60;
            scene.FrameSeconds = () => { double step = dt; dt = 0; return step; };
            yield return null;
            var box = scene.Display.Body(8).transform;
            scene.HandlePointer(Camera.main.WorldToScreenPoint(box.position));
            Assert.AreEqual("8", hud.Target.text);
            Assert.Zero(scene.Session.Pending);
            yield return null;
            Click(hud.randomPush.name);
            Assert.AreEqual(1, scene.Session.Pending);
        }

        [UnityTest]
        public IEnumerator BodiesAgainstAllFourCornersCanBeSelectedBesideTheHud()
        {
            yield return SceneManager.LoadSceneAsync("PhysicsSandboxSingle");
            var scene = Object.FindFirstObjectByType<SandboxScene>();
            yield return WaitForWorld(scene);
            var hud = Object.FindFirstObjectByType<SandboxHud>();
            var panel = (RectTransform)hud.Target.transform.parent;
            var corners = new[] { new Vector2(-9, -9), new Vector2(-9, 9), new Vector2(9, -9), new Vector2(9, 9) };
            for (int i = 0; i < corners.Length; i++)
            {
                var shape = i % 2 == 0 ? AiNative.Physics.ShapeKind.Sphere : AiNative.Physics.ShapeKind.Box;
                scene.Submit(new AiNative.PhysicsSandbox.SpawnBody(shape, new System.Numerics.Vector3(.5f),
                    new System.Numerics.Vector3(corners[i].x, .5f, corners[i].y)));
            }
            scene.FrameSeconds = () => 1d / 60;
            yield return null;
            scene.Paused = true;
            for (int i = 0; i < corners.Length; i++)
            {
                var id = (ulong)(8 + i);
                Vector2 point = Camera.main.WorldToScreenPoint(scene.Display.Body(id).transform.position);
                Assert.Greater(point.x, RectTransformUtility.WorldToScreenPoint(null, panel.TransformPoint(panel.rect.max)).x);
                Assert.True(Camera.main.pixelRect.Contains(point));
                scene.HandlePointer(point);
                Assert.AreEqual(id.ToString(), hud.Target.text);
            }
        }

        [UnityTest]
        public IEnumerator AutoPushFollowsSelectionWaitsAfterPauseAndStopsOnRemovalOrRestart()
        {
            yield return SceneManager.LoadSceneAsync("PhysicsSandboxSingle");
            var scene = Object.FindFirstObjectByType<SandboxScene>();
            double dt = 0;
            scene.FrameSeconds = () => { double elapsed = dt; dt = 0; return elapsed; };
            yield return WaitForWorld(scene);
            var hud = Object.FindFirstObjectByType<SandboxHud>();
            var label = hud.autoPush.GetComponentInChildren<Text>();
            scene.Spawn(AiNative.Physics.ShapeKind.Box);
            dt = 1d / 60;
            yield return null;
            long before = scene.Session.Submitted;
            Click(hud.autoPush.name);
            Assert.AreEqual(before + 1, scene.Session.Submitted);
            Assert.AreEqual("停止自动推", label.text);
            scene.Paused = true;
            yield return new WaitForSecondsRealtime(.85f);
            Assert.AreEqual(before + 1, scene.Session.Submitted);
            EventSystem.current.SetSelectedGameObject(hud.Target.gameObject);
            hud.Target.ActivateInputField();
            yield return null;
            Assert.True(hud.Target.isFocused);
            hud.Target.text = "";
            yield return null;
            Assert.AreEqual("停止自动推", label.text);
            hud.Target.text = "8";
            hud.Target.DeactivateInputField();
            scene.Paused = false;
            yield return null;
            Assert.AreEqual(before + 1, scene.Session.Submitted);
            float deadline = Time.realtimeSinceStartup + 2;
            while (scene.Session.Submitted == before + 1 && Time.realtimeSinceStartup < deadline) { yield return null; }
            Assert.AreEqual(before + 2, scene.Session.Submitted);
            dt = 1d / 60;
            yield return null;
            var velocity = scene.Frames.Current.State[7].Velocity;
            Assert.Greater(velocity.X * velocity.X + velocity.Z * velocity.Z, .001f);
            scene.Remove(8);
            dt = 1d / 60;
            yield return null;
            Assert.AreEqual("自动随机推", label.text);
            long removed = scene.Session.Submitted;
            yield return new WaitForSecondsRealtime(.85f);
            Assert.AreEqual(removed, scene.Session.Submitted);
            hud.Target.text = "2";
            yield return null;
            Click(hud.autoPush.name);
            scene.Restart();
            Assert.AreEqual("自动随机推", label.text);
            yield return new WaitForSecondsRealtime(.85f);
            Assert.Zero(scene.Session.Submitted);
        }

        [UnityTest]
        public IEnumerator GameViewPointerQueuesInputWhilePaused()
        {
            yield return SceneManager.LoadSceneAsync("PhysicsSandboxSingle");
            var scene = Object.FindFirstObjectByType<SandboxScene>();
            scene.FrameSeconds = () => 0;
            yield return WaitForWorld(scene);
            scene.Restart();
            yield return null;
            Click("Pause");
            Assert.True(scene.Paused);
            Click("Spawn sphere");
            yield return null;
            Assert.AreEqual(1, scene.Session.Pending);
            Assert.AreEqual(0, scene.Session.Tick);
            Click("Pause");
            Assert.False(scene.Paused);
            double time = 1d / 60;
            scene.FrameSeconds = () => { double delta = time; time = 0; return delta; };
            yield return null;
            Assert.AreEqual(1, scene.Session.Tick);
            Assert.AreEqual(8, scene.Display.Count);
        }
    }
}
