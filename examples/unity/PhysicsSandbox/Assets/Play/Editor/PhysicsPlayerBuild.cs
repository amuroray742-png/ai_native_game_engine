using AiNative.UnityCore.Assets.Editor;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace AiNative.Examples.PhysicsPlay.Editor
{
    public static class PhysicsPlayerBuild
    {
        public static void Mono() => Build(ScriptingImplementation.Mono2x);
        public static void Il2Cpp() => Build(ScriptingImplementation.IL2CPP);
        public static void MacIl2Cpp() => Build(ScriptingImplementation.IL2CPP, BuildTarget.StandaloneOSX);

        // Run with -buildTarget Android so the bundled UI and its shaders match the Player.
        public static void AndroidArena()
        {
            string[] args = System.Environment.GetCommandLineArgs();
            int index = System.Array.IndexOf(args, "-playerOutput");
            if (index < 0 || index + 1 == args.Length || EditorUserBuildSettings.activeBuildTarget != BuildTarget.Android)
            { throw new System.ArgumentException("Specify -buildTarget Android and -playerOutput <apk>."); }
            SandboxContent.BuildContent();
            bool internet = PlayerSettings.Android.forceInternetPermission;
            try
            {
                PlayerSettings.Android.forceInternetPermission = true;
                var report = AssetPlayerBuildSupport.BuildDeployedPlayer(new BuildPlayerOptions
                {
                    scenes = new[] { "Assets/Scenes/PhysicsSandbox.unity" }, target = BuildTarget.Android,
                    locationPathName = System.IO.Path.GetFullPath(args[index + 1])
                });
                if (report.summary.result != BuildResult.Succeeded)
                { throw new System.InvalidOperationException("Android arena build failed: " + report.summary.result); }
            }
            finally { PlayerSettings.Android.forceInternetPermission = internet; }
        }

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
