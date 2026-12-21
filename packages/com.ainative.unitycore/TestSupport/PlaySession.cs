#nullable enable
namespace AiNative.UnityCore.TestSupport
{
    /// <summary>仅供测试模拟 Unity 生命周期，触发真实的应用清理。</summary>
    public static class PlaySession
    {
        public static void ResetForPlay() => Core.ResetForPlay();
        public static void RetireCurrent() => Core.RetireCurrent();
    }
}
