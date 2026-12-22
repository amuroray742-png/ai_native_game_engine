#if AINATIVE_ACCEPTANCE
using AiNative.UnityCore.UI;
using UnityEngine;

namespace AiNative.UIDemo
{
    // 只有按需启用的 Player 契约测试才会在窗口未激活时挂载此组件。
    public sealed class UIDemoSortingActivation : MonoBehaviour
    {
        public Canvas Injected { get; private set; }

        private void OnEnable()
        {
            Injected = GetComponent<UIView>().Visual.gameObject.AddComponent<Canvas>();
            Injected.overrideSorting = true;
            Injected.sortingOrder = 99;
        }
    }
}
#endif
