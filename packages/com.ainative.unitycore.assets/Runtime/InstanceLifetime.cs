using Cysharp.Threading.Tasks;
using UnityEngine;

namespace AiNative.UnityCore.Assets
{
    internal sealed class InstanceLifetime : MonoBehaviour
    {
        internal readonly UniTaskCompletionSource Completion = new UniTaskCompletionSource();
        private AssetLease<GameObject> _lease;
        internal void Bind(AssetLease<GameObject> lease)
        {
            _lease = lease;
            ObserveDestructionAsync(gameObject).Forget(Debug.LogException);
        }
        // Unity 不会为从未激活过的对象调用 OnDestroy。
        private async UniTask ObserveDestructionAsync(GameObject instance)
        {
            await UniTask.WaitUntil(() => instance == null, PlayerLoopTiming.LastPostLateUpdate);
            Release();
        }
        // 其他组件可能仍在各自的 OnDestroy 中使用依赖。
        // 普通销毁等到 GameObject 变为 null 才释放。
        // ForceDestroy 在 DestroyImmediate 返回且所有组件回调均结束后显式释放。
        internal void Release()
        {
            _lease?.Dispose();
            _lease = null;
            Completion.TrySetResult();
        }
    }
}
