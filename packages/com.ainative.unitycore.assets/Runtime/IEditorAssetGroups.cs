#if UNITY_EDITOR
namespace AiNative.UnityCore.Assets
{
    /// <summary>供编辑器内的游戏入口读取已配置的资源组。Player 不包含此接口或编辑器构建实现。</summary>
    public interface IEditorAssetGroups
    {
        string LastBuildPath { get; }
        int LastBuildVersion { get; }
        AssetsModule CreateConfigured();
    }
}
#endif
