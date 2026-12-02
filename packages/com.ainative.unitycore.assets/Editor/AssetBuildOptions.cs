using System;
using UnityEditor;
using UnityEngine;

namespace AiNative.UnityCore.Assets.Editor
{
    public enum AssetBuildBackend { ScriptableBuildPipeline = 0, Builtin = 1 }

    public sealed class AssetBuildOptions
    {
        public bool UseCache = true;
        public BuildTarget Target = BuildTarget.StandaloneWindows64;
    }

    [Serializable]
    internal sealed class AssetBuildMetadata
    {
        public int FormatVersion = 1;
        public int ContentVersion;
        public AssetBuildBackend Backend;
        public string UnityVersion = Application.unityVersion;
        public string SbpVersion = "";
        public bool UseCache;
        public string CachePolicyReason = "";
        public string PreservationFile = "";
        public string PreservationSha256 = "";
    }
}
