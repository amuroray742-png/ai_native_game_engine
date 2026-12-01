using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

internal static class OpenStarterScene
{
    [InitializeOnLoadMethod]
    private static void OnEditorStart()
    {
        const string key = "ClickGame.OpenedStartupScene";
        if (Application.isBatchMode || SessionState.GetBool(key, false)) { return; }
        SessionState.SetBool(key, true);
        EditorApplication.delayCall += () =>
        {
            var scene = SceneManager.GetActiveScene();
            if (!EditorApplication.isPlayingOrWillChangePlaymode && scene.path == "" && !scene.isDirty)
            {
                EditorSceneManager.OpenScene("Assets/Scenes/Main.unity");
            }
        };
    }
}
