using System.Collections;
using AiNative.Examples.PhysicsPlay;
using AiNative.Physics.Jolt;
using NUnit.Framework;
using UnityEngine;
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
