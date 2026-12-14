using AiNative.UnityCore.Assets.Editor;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace AiNative.Examples.PhysicsPlay.Editor
{
    public static class PhysicsPlayerBuild
    {
        public static void Mono() => Build(ScriptingImplementation.Mono2x);
        public static void Il2Cpp() => Build(ScriptingImplementation.IL2CPP);
        public static void MacIl2Cpp() => Build(ScriptingImplementation.IL2CPP, BuildTarget.StandaloneOSX);

        public static void MacRelease() => StandaloneAcceptanceBuild.Build(
            new[] { "Assets/Scenes/PhysicsSandbox.unity" }, ScriptingImplementation.IL2CPP,
            BuildTarget.StandaloneOSX, acceptance: false);

        // 使用 -buildTarget Android，使打包的 UI 和着色器与 Player 目标一致。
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

        private static void Build(ScriptingImplementation backend, BuildTarget platform = BuildTarget.StandaloneWindows64)
        {
            bool previous = PlayerSettings.enableFrameTimingStats;
            try
            {
                PlayerSettings.enableFrameTimingStats = true;
                StandaloneAcceptanceBuild.Build(
                    new[] { "Assets/Scenes/PhysicsSandbox.unity" }, backend, platform);
            }
            finally { PlayerSettings.enableFrameTimingStats = previous; }
        }
    }
}
