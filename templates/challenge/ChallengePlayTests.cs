using System.Collections;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace Challenge.Tests
{
    public sealed class ChallengePlayTests
    {
        [UnityTest]
        public IEnumerator OpeningAndPlayingMovesTheMarker()
        {
            yield return SceneManager.LoadSceneAsync("Main");
            yield return null;
            float deadline = Time.realtimeSinceStartup + 25;
            while (GameObject.Find("Token") == null && Time.realtimeSinceStartup < deadline)
            {
                var single = GameObject.Find("Single");
                if (single != null) { single.GetComponent<Button>().onClick.Invoke(); }
                yield return null;
            }
            var marker = GameObject.Find("Token").GetComponent<RectTransform>();
            Assert.That(marker.anchoredPosition.x, Is.EqualTo(-200f));
            GameObject.Find(Round.Right).GetComponent<Button>().onClick.Invoke();
            while (marker.anchoredPosition.x <= -200 && Time.realtimeSinceStartup < deadline)
            { yield return null; }
            Assert.That(marker.anchoredPosition.x, Is.GreaterThan(-200f));
            var save = GameObject.Find("Save A");
            if (save == null)
            {
                Assert.IsFalse(System.IO.Directory.Exists(System.IO.Path.Combine(Application.dataPath, "PlayerSave")),
                    "The installed save feature must expose Save A.");
                yield break;
            }
            var status = GameObject.Find("Save status").GetComponent<Text>();
            while (status.text == "Save status" && Time.realtimeSinceStartup < deadline) { yield return null; }
            Assert.AreEqual("Success", status.text);
            yield return WaitForSaveBoundary(deadline);
            save.GetComponent<Button>().onClick.Invoke();
            while (!status.text.StartsWith("Saved ") && Time.realtimeSinceStartup < deadline) { yield return null; }
            Assert.IsTrue(status.text.StartsWith("Saved "), status.text);
            if (Round.Id == "relay-run")
            {
                // Queue an input and deliver loss of focus before the next simulation step.
                var view = Object.FindFirstObjectByType<ChallengeScreen>();
                long revision = view.LocalRevision;
                status.text = "Waiting for autosave";
                GameObject.Find(Round.Left).GetComponent<Button>().onClick.Invoke();
                Assert.IsTrue(view.HasPendingLocalInput);
                GameObject.Find("Player saves").SendMessage("OnApplicationFocus", false);
                Assert.AreEqual(revision, view.LocalRevision);
                Assert.IsFalse(status.text.StartsWith("Saved "));
                while (!status.text.StartsWith("Saved ") && Time.realtimeSinceStartup < deadline) { yield return null; }
                Assert.IsTrue(status.text.StartsWith("Saved "), status.text);
                Assert.Greater(view.LocalRevision, revision);
            }

            yield return SceneManager.LoadSceneAsync("Main");
            do
            {
                var button = GameObject.Find("Single");
                if (button != null) { button.GetComponent<Button>().onClick.Invoke(); }
                yield return null;
            } while (GameObject.Find("Save status") == null && Time.realtimeSinceStartup < deadline);
            status = GameObject.Find("Save status").GetComponent<Text>();
            while (status.text == "Save status" && Time.realtimeSinceStartup < deadline) { yield return null; }
            bool checkpoint = Round.Id == "puck-rush";
            yield return WaitForSaveBoundary(deadline);
            GameObject.Find(checkpoint ? "Restart A" : "Load A").GetComponent<Button>().onClick.Invoke();
            while (!status.text.StartsWith("Loaded ") && Time.realtimeSinceStartup < deadline) { yield return null; }
            Assert.IsTrue(status.text.StartsWith("Loaded "), status.text);
            marker = GameObject.Find("Token").GetComponent<RectTransform>();
            Assert.AreEqual(checkpoint, marker.anchoredPosition.x == -200f);
            if (Round.Id == "last-stone")
            {
                float restored = marker.anchoredPosition.x;
                GameObject.Find(Round.Left).GetComponent<Button>().onClick.Invoke();
                Assert.Greater(marker.anchoredPosition.x, restored);
            }
        }

        private static IEnumerator WaitForSaveBoundary(float deadline)
        {
            // 首次呈现移动时，本帧的四步额度可能已经用完。
            var game = Object.FindFirstObjectByType<ChallengeScreen>();
            Assert.IsNotNull(game);
            while (!game.CanSaveLocal && Time.realtimeSinceStartup < deadline) { yield return null; }
            Assert.IsTrue(game.CanSaveLocal, "Local session never reached a save or load boundary.");
        }
    }
}
