using System;
using System.IO;
using System.Linq;
using AiNative.UnityCore.Assets.Editor;
using AiNative.Unity.Localization.Editor;
using UnityEditor;
using UnityEngine;

namespace AiNative.Examples.PhysicsPlay.Editor
{
    public static class SandboxContent
    {
        [MenuItem("PhysicsSandbox/Build and deploy presentation content")]
        public static void BuildContent()
        {
            var groups = AssetDatabase.LoadAssetAtPath<AssetGroups>("Assets/Presentation/ResourceGroups.asset");
            if (groups == null) { throw new InvalidOperationException("Missing Sandbox presentation resource groups."); }
            var build = UnityEngine.Object.Instantiate(groups);
            try
            {
                StartupBuildCheck.ValidateEmbedded("Assets/Resources/AiNativeLocalization.json",
                    ("StartupFailure", 0), ("Retry", 0));
                var text = AssetDatabase.LoadAssetAtPath<TextAsset>("Assets/Localization/AiNativeBusiness.json");
                if (text == null) { throw new InvalidOperationException("Prepare localization before building content."); }
                build.Groups = build.Groups.Append(new ResourceGroup
                {
                    Id = "BusinessText", Assets = new[] { new ResourceAddress { Asset = text } }
                }).ToArray();
                string output = Path.GetFullPath("BuildArtifacts/Sandbox/" + Guid.NewGuid().ToString("N"));
                AssetBuilder.Build(build, output, new AssetBuildOptions { Target = EditorUserBuildSettings.activeBuildTarget });
                AssetDeployment.CopyLatestToStreamingAssets(build);
            }
            finally { UnityEngine.Object.DestroyImmediate(build); }
            AssetDatabase.Refresh();
        }
    }
}
