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
        }
    }
}
