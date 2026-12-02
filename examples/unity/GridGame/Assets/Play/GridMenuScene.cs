using UnityEngine;

namespace AiNative.Examples.GridGame.Play
{
    public sealed class GridMenuScene : MonoBehaviour
    {
        private GridUiApplication _app;
        private void OnEnable()
        {
            _app = FindFirstObjectByType<GridUiApplication>() ?? GridUiApplication.Create();
            _app.AttachWindow<GridMenu>(this);
        }
        private void OnDisable() => _app.DetachWindow(this);
    }
}
