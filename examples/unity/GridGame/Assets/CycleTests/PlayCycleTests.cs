using System;
using System.Collections;
using AiNative.Examples.GridGame.Play;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;

namespace AiNative.Examples.GridGame.PlayTests
{
    public sealed class PlayCycleTests
    {
        [Test]
        public void UnfocusedMultiplayerClientIsConfiguredToKeepRunning()
        {
            Assert.That(PlayerSettings.runInBackground, Is.True,
                "The unfocused GridGame client must keep processing Gateway heartbeats.");
        }

        [UnityTest]
        public IEnumerator TwoPlayEntriesCreateFreshSessionsAndReleaseOnBothExits()
        {
            Assume.That(EditorSettings.enterPlayModeOptionsEnabled &&
                EditorSettings.enterPlayModeOptions.HasFlag(EnterPlayModeOptions.DisableDomainReload),
                "This case exercises two entries in the same domain.");
            EditorSceneManager.OpenScene("Assets/Scenes/GridGameSingle.unity");
            for (int cycle = 0; cycle < 2; cycle++)
            {
                yield return new EnterPlayMode(expectDomainReload: false);
                Assert.True(Application.isPlaying);
                var bootstrap = UnityEngine.Object.FindFirstObjectByType<GridGameBootstrap>();
                float deadline = Time.realtimeSinceStartup + 20;
                while (!bootstrap.UIReady && bootstrap.UIError == null && Time.realtimeSinceStartup < deadline) { yield return null; }
                Assert.IsNull(bootstrap.UIError);
                Assert.True(bootstrap.UIReady);
                var session = bootstrap.Session;
                Assert.AreEqual(0, session.Tick);
                bootstrap.Advance();
                Assert.AreEqual(1, session.Tick);
                yield return new ExitPlayMode();
                Assert.False(EditorApplication.isPlaying);
                Assert.Throws<ObjectDisposedException>(() => session.CaptureObservation());
            }
        }
    }
}
