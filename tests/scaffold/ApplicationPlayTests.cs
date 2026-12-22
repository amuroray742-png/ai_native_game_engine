#nullable enable
using System.Collections;
using System.Linq;
using AiNative.Unity;
using AiNative.UnityCore;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;

public sealed class ApplicationPlayTests
{
    [UnityTest]
    public IEnumerator ReopeningMainKeepsOneApplicationAndOneMenu()
    {
        GameObject? firstRoot = null;
        for (int visit = 0; visit < 2; visit++)
        {
            yield return SceneManager.LoadSceneAsync("Main");
            float deadline = Time.realtimeSinceStartup + 15;
            while (GameObject.Find("Single") == null && Time.realtimeSinceStartup < deadline)
            {
                yield return null;
            }
            Assert.IsTrue(Core.Inst.IsRunning);
            Assert.IsNotNull(Core.Inst.RootGameObject);
            if (visit == 0) { firstRoot = Core.Inst.RootGameObject; }
            Assert.AreSame(firstRoot, Core.Inst.RootGameObject);
            Assert.IsNotNull(firstRoot!.transform.Find("Game room UI"));
            var buttons = Object.FindObjectsByType<Button>(FindObjectsSortMode.None);
            Assert.AreEqual(1, buttons.Count(button => button.name == "Single"));
            int saveMenus = System.IO.Directory.Exists(System.IO.Path.Combine(Application.dataPath, "PlayerSave")) ? 1 : 0;
            Assert.AreEqual(saveMenus, buttons.Count(button => button.name == "Save A"));
            var view = Object.FindFirstObjectByType<GameSessionView>();
            Assert.IsFalse(view.IsLocal);
            buttons.Single(button => button.name == "Single").onClick.Invoke();
            while (!view.IsLocal && Time.realtimeSinceStartup < deadline) { yield return null; }
            Assert.IsTrue(view.IsLocal);
            Assert.AreEqual(1, view.LocalGeneration);
        }
    }
}
