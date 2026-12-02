#nullable enable
using UnityEngine;
using UnityEngine.SceneManagement;

namespace AiNative.Examples.GridGame.Play
{
    // One scene owns its form, connection and input. A second additive test client has no interactive panel.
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
