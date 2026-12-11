using UnityEngine;

namespace AiNative.UnityCore.UI
{
    // Graphic 遇到启用独立排序的 Canvas 就停止检查祖先节点。
    // 在该层继续应用窗口输入策略，并保留预设的排序方式。
    internal sealed class UICanvasInputGate : MonoBehaviour, ICanvasRaycastFilter
    {
        internal CanvasGroup Owner;
        public bool IsRaycastLocationValid(Vector2 screenPoint, Camera eventCamera) =>
            Owner != null && Owner.blocksRaycasts;
    }
}
