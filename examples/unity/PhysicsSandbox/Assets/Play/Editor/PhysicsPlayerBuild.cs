using AiNative.UnityCore.Assets.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace AiNative.Examples.PhysicsPlay.Editor
{
    public static class PhysicsPlayerBuild
    {
        public static void Mono() => Build(ScriptingImplementation.Mono2x);
        public static void Il2Cpp() => Build(ScriptingImplementation.IL2CPP);
        public static void MacIl2Cpp() => Build(ScriptingImplementation.IL2CPP, BuildTarget.StandaloneOSX);

        private static void Build(ScriptingImplementation backend, BuildTarget platform = BuildTarget.StandaloneWindows64) =>
            StandaloneAcceptanceBuild.Build(
                new[] { "Assets/Scenes/PhysicsSandbox.unity", "Assets/Scenes/PhysicsSandboxSingle.unity" },
                backend, platform, PrepareScene);

        private static void PrepareScene()
        {
            var scene = EditorSceneManager.OpenScene("Assets/Scenes/PhysicsSandboxSingle.unity");
            if (UnityEngine.Object.FindFirstObjectByType<PhysicsPlayerSmoke>() == null)
            {
                var marker = new GameObject("Physics Player Acceptance");
                marker.AddComponent<PhysicsPlayerSmoke>();
                EditorSceneManager.SaveScene(scene);
            }
        }
    }
}
