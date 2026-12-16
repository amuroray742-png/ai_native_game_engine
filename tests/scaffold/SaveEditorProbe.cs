using System;
using System.Collections;
using System.IO;
using System.Linq;
using AiNative.Save.Storage;
using AiNative.Save.Tools;
using GameClient;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UI;

public sealed class SaveEditorProbe
{
    [UnityTest]
    public IEnumerator LaunchWithReload() => Launch(false);

    [UnityTest]
    public IEnumerator LaunchWithoutReload() => Launch(true);

    private static IEnumerator Launch(bool disable)
    {
        const string key = "AiNative.Save.Start.game";
        var enabled = EditorSettings.enterPlayModeOptionsEnabled;
        var options = EditorSettings.enterPlayModeOptions;
        try
        {
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = disable ? EnterPlayModeOptions.DisableDomainReload : EnterPlayModeOptions.None;
            EditorSceneManager.OpenScene("Assets/Scenes/Main.unity");
            var store = new FileSaveStore(Path.Combine(Application.persistentDataPath, "saves-test", "game"));
            var commands = new SaveConsole(store, new ScoreRecipe());
            string id = Guid.NewGuid().ToString("N");
            string request = "{\"op\":\"construct\",\"profile\":\"" + id + "\",\"slot\":\"story\",\"point\":\"a\",\"field\":\"score\",\"value\":23}";
            string response = commands.ExecuteAsync(request).GetAwaiter().GetResult();
            StringAssert.Contains("\"ok\":true", response);
            SessionState.SetString(key, id + "/story/a");
            yield return new EnterPlayMode();
            double deadline = EditorApplication.timeSinceStartup + 25;
            while (EditorApplication.timeSinceStartup < deadline)
            {
                GameObject score = GameObject.Find("Score");
                if (score != null && score.GetComponent<Text>().text == "23") { break; }
                yield return null;
            }
            Assert.AreEqual("23", GameObject.Find("Score").GetComponent<Text>().text);
            var status = GameObject.Find("Save status").GetComponent<Text>();
            while (!status.text.StartsWith("Loaded ") && EditorApplication.timeSinceStartup < deadline) { yield return null; }
            GameObject.Find("Add point").GetComponent<Button>().onClick.Invoke();
            GameObject.Find("Load A").GetComponent<Button>().onClick.Invoke();
            while (status.text != "Unsaved progress" && EditorApplication.timeSinceStartup < deadline) { yield return null; }
            Assert.AreEqual("Unsaved progress", status.text);
            GameObject.Find("Cancel").GetComponent<Button>().onClick.Invoke();
            while (status.text != "Kept current game" && EditorApplication.timeSinceStartup < deadline) { yield return null; }
            Assert.AreEqual("24", GameObject.Find("Score").GetComponent<Text>().text);
            GameObject.Find("Load A").GetComponent<Button>().onClick.Invoke();
            while (status.text != "Unsaved progress" && EditorApplication.timeSinceStartup < deadline) { yield return null; }
            GameObject.Find("Save changes").GetComponent<Button>().onClick.Invoke();
            while (!status.text.StartsWith("Loaded 23") && EditorApplication.timeSinceStartup < deadline) { yield return null; }
            StringAssert.StartsWith("Loaded 23", status.text);
            Assert.AreEqual(2, CountPoints(store, id));

            static int CountPoints(FileSaveStore files, string profile)
            {
                return files.ListProfilesAsync().GetAwaiter().GetResult().Single(p => p.Id == profile).Points.Count;
            }
            yield return new ExitPlayMode();
        }
        finally
        {
            SessionState.EraseString(key);
            EditorSettings.enterPlayModeOptions = options;
            EditorSettings.enterPlayModeOptionsEnabled = enabled;
        }
    }
}
