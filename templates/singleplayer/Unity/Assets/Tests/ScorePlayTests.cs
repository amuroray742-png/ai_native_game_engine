using System.Collections;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace ClickGame.Tests
{
    public sealed class ScorePlayTests
    {
        [UnityTest]
        public IEnumerator ClickShowsTheScoreFromTheGameRules()
        {
            yield return SceneManager.LoadSceneAsync("Main");
            yield return null;
            float deadline = Time.realtimeSinceStartup + 15;
            while (GameObject.Find("Add point") == null && Time.realtimeSinceStartup < deadline)
            {
                var single = GameObject.Find("Single");
                if (single != null) { single.GetComponent<Button>().onClick.Invoke(); }
                yield return null;
            }
            Assert.That(GameObject.Find("Add point"), Is.Not.Null, "The game or its single-player menu failed to open.");
            var button = GameObject.Find("Add point").GetComponent<Button>();
            var label = GameObject.Find("Score").GetComponent<Text>();
            string folder = Application.streamingAssetsPath;
            string path = System.IO.Path.Combine(folder, "Config", "game.scenario.json");
            if (!System.IO.File.Exists(path)) { path = System.IO.Path.Combine(folder, "game.scenario.json"); }
            var scenario = AiNative.Hosting.JsonData.Parse(System.IO.File.ReadAllBytes(path));
            int initial = scenario.GetProperty("configuration").GetProperty("initialScore").GetInt32();
            Assert.That(label.text, Is.EqualTo(initial.ToString()));
            var click = new PointerEventData(EventSystem.current) { button = PointerEventData.InputButton.Left };
            Assert.That(ExecuteEvents.Execute(button.gameObject, click, ExecuteEvents.pointerClickHandler), Is.True);
            using (var rules = new ScoreRules(initial))
            {
                rules.Execute(new Click(), new AiNative.Core.DeterministicRandom(0));
                Assert.That(label.text, Is.EqualTo(rules.GetState().ToString()));
            }
            Debug.Log("Score after click: " + label.text);
        }
    }
}
