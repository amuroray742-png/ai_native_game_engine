using AiNative.UnityCore.Assets.Editor;
using UnityEditor;

public static class AssetsMetalBuild
{
    public static void Ordinary() => Build(false);
    public static void Acceptance() => Build(true);

    private static void Build(bool acceptance)
    {
        bool strict = PlayerSettings.strictShaderVariantMatching;
        try
        {
            PlayerSettings.strictShaderVariantMatching = true;
            StandaloneAcceptanceBuild.Build(new[] { "Assets/Bootstrap.unity" },
                ScriptingImplementation.IL2CPP, BuildTarget.StandaloneOSX, acceptance: acceptance);
        }
        finally
        {
            PlayerSettings.strictShaderVariantMatching = strict;
        }
    }
}
