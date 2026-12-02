#nullable enable
using FMODUnity;

namespace AiNative.UnityCore.Audio
{
    /// <summary>在 UnityCore 运行期间，从主线程播放已加载 Bank 中的二维 FMOD 事件。</summary>
    public interface IAudio
    {
        /// <summary>播放一次二维短音效。允许重叠，循环事件会被拒绝。</summary>
        void PlaySound(EventReference sound);

        /// <summary>从头播放一首二维音乐，并立即停止上一首。循环由 FMOD Studio 事件定义。</summary>
        void PlayMusic(EventReference music);

        /// <summary>立即停止本模块当前音乐。重复停止安全。</summary>
        void StopMusic();
    }
}
