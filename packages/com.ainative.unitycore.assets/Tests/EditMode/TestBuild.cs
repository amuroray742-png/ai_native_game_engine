using AiNative.UnityCore.Assets.Editor;
using UnityEditor;

namespace AiNative.UnityCore.Assets
{
    internal static class TestBuild
    {
        // 资源构建与本轮 Editor 的目标一致，不在测试期间切换平台或依赖额外的构建模块。
        internal static AssetBuildOptions ActiveTarget()
        {
            return new AssetBuildOptions { Target = EditorUserBuildSettings.activeBuildTarget };
        }
    }
}
