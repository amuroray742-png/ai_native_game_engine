using System.Threading;
using Cysharp.Threading.Tasks;

namespace AiNative.UnityCore.Interfaces
{
    /// <summary>可选的主线程异步收尾，在 Shut 之前执行。令牌仅表示强制退役。
    /// 取消后，实现方须隔离并回收迟到的结果。Shut 仍需同步且幂等。</summary>
    public interface IAsyncShutdownModule
    {
        UniTask ShutdownAsync(ICore core, CancellationToken forcedExit);
    }
}
