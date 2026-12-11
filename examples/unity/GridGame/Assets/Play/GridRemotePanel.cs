#nullable enable
using UnityEngine;
using UnityEngine.SceneManagement;

namespace AiNative.Examples.GridGame.Play
{
    // 每个场景拥有自己的表单、连接及输入。以叠加方式加载的第二个测试客户端省略交互面板。
    public sealed class GridRemotePanel : MonoBehaviour
    {
        private GridUiApplication _app = null!;
        private void Start()
        {
            _app = GetComponent<GridRemoteController>().Application;
            Attach();
        }
        private void OnEnable()
        {
            if (_app != null) { Attach(); }
        }
        private void Attach()
        {
            if (gameObject.scene == SceneManager.GetActiveScene())
            { _app.AttachWindow<GridRemoteView>(this); }
        }
        private void OnDisable()
        {
            if (_app != null) { _app.DetachWindow(this); }
        }
    }
}
