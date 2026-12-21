using AiNative.UnityCore.Assets.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;

namespace AiNative.Examples.GridGame.Play.Editor
{
    public static class GridPlayerBuild
    {
        public static void Mono() => Build(ScriptingImplementation.Mono2x);
        public static void Il2Cpp() => Build(ScriptingImplementation.IL2CPP);
        public static void RemoteIl2Cpp() => Build(ScriptingImplementation.IL2CPP);
        public static void MacIl2Cpp() => Build(ScriptingImplementation.IL2CPP, BuildTarget.StandaloneOSX);

        public static void MacRelease() => StandaloneAcceptanceBuild.Build(
            new[] { "Assets/Scenes/GridGame.unity", "Assets/Scenes/GridGameSingle.unity", "Assets/Scenes/GridGameRemote.unity" },
            ScriptingImplementation.IL2CPP, BuildTarget.StandaloneOSX, acceptance: false);

        public static void RunRemoteEditor()
        {
            EditorSceneManager.OpenScene("Assets/Scenes/GridGame.unity");
            // 首次进入 Play Mode 触发域重载前，先让 Editor 初始化搜索索引。
            EditorApplication.delayCall += EditorApplication.EnterPlaymode;
        }

        private static void Build(ScriptingImplementation backend, BuildTarget platform = BuildTarget.StandaloneWindows64) =>
            StandaloneAcceptanceBuild.Build(
                new[] { "Assets/Scenes/GridGame.unity", "Assets/Scenes/GridGameSingle.unity", "Assets/Scenes/GridGameRemote.unity" },
                backend, platform);
    }
}
