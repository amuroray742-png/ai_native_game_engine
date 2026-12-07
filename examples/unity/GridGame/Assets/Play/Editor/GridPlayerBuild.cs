using System;
using System.IO;
using AiNative.UnityCore.Assets.Editor;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace AiNative.Examples.GridGame.Play.Editor
{
    public static class GridPlayerBuild
    {
        public static void Mono() => Build(ScriptingImplementation.Mono2x);
        public static void Il2Cpp() => Build(ScriptingImplementation.IL2CPP);
        public static void RemoteIl2Cpp() => Build(ScriptingImplementation.IL2CPP);
        public static void MacIl2Cpp() => Build(ScriptingImplementation.IL2CPP, BuildTarget.StandaloneOSX);

        public static void RunRemoteEditor()
        {
            EditorSceneManager.OpenScene("Assets/Scenes/GridGame.unity");
            // Let the Editor initialize its search index before the first Play mode domain reload.
            EditorApplication.delayCall += EditorApplication.EnterPlaymode;
        }

        private static void Build(ScriptingImplementation backend, BuildTarget platform = BuildTarget.StandaloneWindows64)
        {
            string[] arguments = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(arguments, "-playerOutput");
            if (index < 0 || index + 1 >= arguments.Length)
            { throw new ArgumentException("-playerOutput is required."); }
            string output = Path.GetFullPath(arguments[index + 1]);
            Directory.CreateDirectory(Path.GetDirectoryName(output));

            var target = NamedBuildTarget.Standalone;
            bool mac = platform == BuildTarget.StandaloneOSX;
            string platformName = BuildPipeline.GetBuildTargetName(platform);
            string previousArch = mac ? EditorUserBuildSettings.GetPlatformSettings(platformName, "Architecture") : "";
            var previousBackend = PlayerSettings.GetScriptingBackend(target);
            var previousStripping = PlayerSettings.GetManagedStrippingLevel(target);
            bool previousDefaultApis = PlayerSettings.GetUseDefaultGraphicsAPIs(platform);
            var previousApis = PlayerSettings.GetGraphicsAPIs(platform);
            try
            {
                if (mac) { EditorUserBuildSettings.SetPlatformSettings(platformName, "Architecture", "ARM64"); }
                PlayerSettings.SetScriptingBackend(target, backend);
                PlayerSettings.SetManagedStrippingLevel(target, ManagedStrippingLevel.Minimal);
                PlayerSettings.SetUseDefaultGraphicsAPIs(platform, false);
                PlayerSettings.SetGraphicsAPIs(platform, new[] { mac ? GraphicsDeviceType.Metal : GraphicsDeviceType.Direct3D11 });
                var options = new BuildPlayerOptions
                {
                    scenes = new[] { "Assets/Scenes/GridGame.unity", "Assets/Scenes/GridGameSingle.unity", "Assets/Scenes/GridGameRemote.unity" },
                    locationPathName = output,
                    target = platform,
                    options = backend == ScriptingImplementation.Mono2x ? BuildOptions.Development : BuildOptions.None
                };
                BuildReport report = AssetPlayerBuildSupport.BuildDeployedPlayer(options);
                if (report.summary.result != BuildResult.Succeeded)
                { throw new InvalidOperationException("GridGame Player build failed: " + report.summary.result); }
            }
            finally
            {
                if (mac) { EditorUserBuildSettings.SetPlatformSettings(platformName, "Architecture", previousArch); }
                PlayerSettings.SetScriptingBackend(target, previousBackend);
                PlayerSettings.SetManagedStrippingLevel(target, previousStripping);
                PlayerSettings.SetGraphicsAPIs(platform, previousApis);
                PlayerSettings.SetUseDefaultGraphicsAPIs(platform, previousDefaultApis);
            }
        }
    }
}
