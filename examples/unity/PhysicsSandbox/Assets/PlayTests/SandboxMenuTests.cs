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
            Assert.AreEqual(0, view.playDownlink.value);
            Drag(view.lobbyDownlink);
            Assert.AreEqual("模拟下行 +350 ms", view.lobbyDownlinkLabel.text);
            Assert.AreEqual(35, view.playDownlink.value);
            Assert.AreEqual("模拟上行 +350 ms", view.lobbyDelayLabel.text);
            Assert.AreEqual(35, view.playDelay.value);
            Assert.AreEqual(0u, JoltWorldFactory.ActiveWorldCount);
            view.back.onClick.Invoke();
            Assert.True(view.menu.activeInHierarchy);
            view.single.onClick.Invoke();
            yield return Window<SandboxHud>();
            var hud = Object.FindFirstObjectByType<SandboxHud>();
            double deadline = Time.realtimeSinceStartupAsDouble + 30;
            while (JoltWorldFactory.ActiveWorldCount == 0 && Time.realtimeSinceStartupAsDouble < deadline)
            { yield return null; }
            Assert.AreEqual(1u, JoltWorldFactory.ActiveWorldCount);
            hud.menu.onClick.Invoke();
            yield return Window<SandboxFrontView>();
            Assert.AreEqual(0u, JoltWorldFactory.ActiveWorldCount);
            Assert.True(Object.FindFirstObjectByType<SandboxFrontView>().menu.activeInHierarchy);
            Object.FindFirstObjectByType<SandboxFrontend>().enabled = false;
            var app = Object.FindFirstObjectByType<SandboxApplication>();
            while (!app.Idle && Time.realtimeSinceStartupAsDouble < deadline) { yield return null; }
            Assert.True(app.Idle);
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
