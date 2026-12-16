using System;
using System.Collections;
using System.IO;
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
