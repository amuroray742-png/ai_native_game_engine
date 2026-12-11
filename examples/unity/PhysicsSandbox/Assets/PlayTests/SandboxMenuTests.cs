using System.Collections;
using System.Collections.Generic;
using AiNative.Examples.PhysicsPlay;
using AiNative.Physics.Jolt;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace AiNative.Examples.PhysicsPlayTests
{
    public sealed class SandboxMenuTests
    {
        [UnityTest]
        public IEnumerator MatchStickSamplesKeyboardAndTouchAndReleasesOnlyItsOwnPointer()
        {
            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            yield return Window<SandboxFrontView>();
            var page = Object.FindFirstObjectByType<SandboxFrontView>();
            page.arena.SetActive(true);
            Canvas.ForceUpdateCanvases();
            var stick = page.stick;
            Assert.AreEqual(new Vector2Int(70, 70), stick.Poll(Vector2.one));
            var rect = (RectTransform)stick.transform;
            var half = rect.rect.center + Vector2.up * (rect.rect.width - stick.knob.rect.width) * .25f;
            var touch = new PointerEventData(EventSystem.current)
                { pointerId = 4, position = RectTransformUtility.WorldToScreenPoint(null, rect.TransformPoint(half)) };
            stick.OnPointerDown(touch);
            var sample = stick.Poll(Vector2.right);
            Assert.AreEqual(0, sample.x);
            Assert.That(sample.y, Is.InRange(49, 50));
            stick.OnPointerUp(new PointerEventData(EventSystem.current) { pointerId = 5 });
            Assert.AreEqual(sample, stick.Poll(Vector2.zero));
            stick.SendMessage("OnApplicationFocus", false);
            Assert.AreEqual(Vector2Int.zero, stick.Poll(Vector2.up));
            stick.OnPointerDown(touch);
            Assert.AreEqual(sample, stick.Poll(Vector2.zero));
            stick.OnPointerUp(touch);
            Assert.AreEqual(Vector2Int.zero, stick.Poll(Vector2.zero));
            Assert.AreEqual(Vector2.zero, stick.knob.anchoredPosition);
            page.arena.SetActive(false);
        }

        [UnityTest]
        public IEnumerator MenuAndLobbyAllocateNoLocalWorldAndSinglePlayerReleasesItOnReturn()
        {
            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            yield return Window<SandboxFrontView>();
            var view = Object.FindFirstObjectByType<SandboxFrontView>();
            Assert.True(view.menu.activeInHierarchy);
            Assert.AreEqual(0u, JoltWorldFactory.ActiveWorldCount);
            view.online.onClick.Invoke();
            Assert.True(view.lobby.activeInHierarchy);
            Assert.False(view.create.IsInteractable());
            yield return null;
            Canvas.ForceUpdateCanvases();
            void Drag(UnityEngine.UI.Slider slider)
            {
                var track = (RectTransform)slider.handleRect.parent;
                var pointer = new PointerEventData(EventSystem.current) { button = PointerEventData.InputButton.Left };
                Vector2 ScreenPoint(float fraction) => RectTransformUtility.WorldToScreenPoint(null,
                    track.TransformPoint(new Vector3(Mathf.Lerp(track.rect.xMin, track.rect.xMax, fraction), track.rect.center.y)));
                pointer.position = ScreenPoint(.3f);
                var hits = new List<RaycastResult>();
                EventSystem.current.RaycastAll(pointer, hits);
                Assert.That(hits, Is.Not.Empty, $"Slider at {pointer.position} on {Screen.width}×{Screen.height}");
                Assert.AreSame(slider.gameObject, ExecuteEvents.GetEventHandler<IDragHandler>(hits[0].gameObject));
                slider.OnPointerDown(pointer);
                pointer.position = ScreenPoint(.7f);
                slider.OnDrag(pointer);
                slider.OnPointerUp(pointer);
            }
            Drag(view.lobbyDelay);
            Assert.AreEqual(0, view.arenaDownlink.value);
            Drag(view.lobbyDownlink);
            Assert.AreEqual("模拟下行 +350 ms", view.lobbyDownlinkLabel.text);
            Assert.AreEqual(35, view.arenaDownlink.value);
            Assert.AreEqual("模拟上行 +350 ms", view.lobbyDelayLabel.text);
            Assert.AreEqual(35, view.arenaDelay.value);
            Assert.AreEqual(0, view.lobbyJitter.value);
            Drag(view.lobbyJitter);
            Assert.AreEqual("延迟波动 ±70 ms", view.lobbyJitterLabel.text);
            Assert.AreEqual(7, view.arenaJitter.value);
            Assert.AreEqual(0u, JoltWorldFactory.ActiveWorldCount);
            view.back.onClick.Invoke();
            Assert.True(view.menu.activeInHierarchy);
            view.single.onClick.Invoke();
            var front = Object.FindFirstObjectByType<SandboxFrontend>();
            Assert.True(view.arena.activeInHierarchy);
            Assert.False(front.OnlineMode);
            Assert.False(view.arenaFrames.gameObject.activeInHierarchy);
            Assert.AreEqual(4, front.Local.Seats.Count);
            Assert.AreEqual(1u, JoltWorldFactory.ActiveWorldCount);
            foreach (var seat in front.Local.Seats) { Assert.AreEqual(5, seat.Lives); }
            view.arenaJump.onClick.Invoke();
            double deadline = Time.realtimeSinceStartupAsDouble + 30;
            while (front.Local.State.Tick < 3 && Time.realtimeSinceStartupAsDouble < deadline) { yield return null; }
            Assert.Greater(front.Local.Seats[0].NextJumpTick, front.Local.State.Tick);
            view.arenaLeave.onClick.Invoke();
            view.cancel.onClick.Invoke();
            Assert.True(view.arena.activeInHierarchy);
            view.arenaLeave.onClick.Invoke();
            view.confirm.onClick.Invoke();
            Assert.AreEqual(0u, JoltWorldFactory.ActiveWorldCount);
            Assert.True(view.menu.activeInHierarchy);
            Object.FindFirstObjectByType<SandboxFrontend>().enabled = false;
            var app = Object.FindFirstObjectByType<SandboxApplication>();
            while (!app.Idle && Time.realtimeSinceStartupAsDouble < deadline) { yield return null; }
            Assert.True(app.Idle);
            var released = app.Diagnostics;
            Assert.AreEqual(0, released.Bundles.Count);
            Assert.AreEqual(0, released.Resources.Count);
            Assert.AreEqual(0, released.PendingOperations);
            Assert.AreEqual(0, released.Errors.Count);
        }

        private static IEnumerator Window<T>() where T : MonoBehaviour
        {
            double deadline = Time.realtimeSinceStartupAsDouble + 30;
            while (Object.FindFirstObjectByType<T>() == null && Time.realtimeSinceStartupAsDouble < deadline)
            { yield return null; }
            Assert.NotNull(Object.FindFirstObjectByType<T>());
        }
    }
}
