using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine.Rendering;

namespace AiNative.UnityCore.Assets.Editor
{
    /// <summary>按 -playerOutput 构建使用已部署资源的 Windows x64 或 macOS ARM64 验收 Player，并还原项目设置。</summary>
    public static class StandaloneAcceptanceBuild
    {
        public static void Build(string[] scenes, ScriptingImplementation backend, BuildTarget platform, Action prepareScenes = null,
            bool acceptance = true)
        {
            string[] arguments = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(arguments, "-playerOutput");
            if (index < 0 || index + 1 >= arguments.Length)
            { throw new ArgumentException("-playerOutput is required."); }
            string output = Path.GetFullPath(arguments[index + 1]);
            Directory.CreateDirectory(Path.GetDirectoryName(output));

            if (platform != BuildTarget.StandaloneWindows64 && platform != BuildTarget.StandaloneOSX)
            { throw new ArgumentOutOfRangeException(nameof(platform)); }
            prepareScenes?.Invoke();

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
                    scenes = scenes,
                    extraScriptingDefines = acceptance ? new[] { "AINATIVE_ACCEPTANCE" } : Array.Empty<string>(),
                    locationPathName = output,
                    target = platform,
                    options = backend == ScriptingImplementation.Mono2x ? BuildOptions.Development : BuildOptions.None
                };
                BuildReport report = AssetPlayerBuildSupport.BuildDeployedPlayer(options);
                if (report.summary.result != BuildResult.Succeeded)
                { throw new InvalidOperationException(platform + " Player build failed: " + report.summary.result); }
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
