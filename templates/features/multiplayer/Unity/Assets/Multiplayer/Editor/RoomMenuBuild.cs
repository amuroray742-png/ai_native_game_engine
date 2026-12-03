using System;
using System.IO;
using System.Linq;
using AiNative.UnityCore.Assets.Editor;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace GameRooms.Editor
{
    public static class RoomMenuBuild
    {
        private static AssetGroups Groups =>
            AssetDatabase.LoadAssetAtPath<AssetGroups>("Assets/Multiplayer/RoomAssets.asset") ??
            throw new InvalidOperationException("Missing Assets/Multiplayer/RoomAssets.asset");

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void UseEditorAssets() => RoomApplication.CreateAssets = () => EditorAssets.CreateConfigured(Groups);

        [MenuItem("Game/Build room UI content")]
        public static void BuildContent()
        {
            var build = UnityEngine.Object.Instantiate(Groups);
            try
            {
                string output = Path.GetFullPath("Library/RoomContent/" + Guid.NewGuid().ToString("N"));
                AssetBuilder.Build(build, output, new AssetBuildOptions { Target = EditorUserBuildSettings.activeBuildTarget });
                AssetDeployment.CopyLatestToStreamingAssets(build);
                AssetDatabase.Refresh();
            }
            finally { UnityEngine.Object.DestroyImmediate(build); }
        }

        [MenuItem("Game/Build Mac client")]
        public static void BuildMac()
        {
            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.StandaloneOSX &&
                !EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.Standalone, BuildTarget.StandaloneOSX))
            { throw new InvalidOperationException("Could not select the Mac player target."); }
            BuildContent();
            bool smoke = Environment.GetCommandLineArgs().Contains("-roomSmokeBuild");
            var options = new BuildPlayerOptions
            {
                target = BuildTarget.StandaloneOSX,
                scenes = EditorBuildSettings.scenes.Where(scene => scene.enabled).Select(scene => scene.path).ToArray(),
                locationPathName = "Build/Mac/Game.app",
                extraScriptingDefines = smoke ? new[] { "ROOM_UI_SMOKE" } : Array.Empty<string>()
            };
            var result = AssetPlayerBuildSupport.BuildDeployedPlayer(options);
            if (result.summary.result != BuildResult.Succeeded)
            { throw new InvalidOperationException("Mac player build failed: " + result.summary.result); }
        }
    }
}
