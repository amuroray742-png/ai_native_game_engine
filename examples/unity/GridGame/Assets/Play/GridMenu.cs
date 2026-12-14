using AiNative.Unity.Input.UI;
using AiNative.UnityCore.UI;
using UnityEngine;
using UnityEngine.UI;

namespace AiNative.Examples.GridGame.Play
{
    public sealed class GridMenu : UIView
    {
        [SerializeField] internal Button single;
        [SerializeField] internal Button online;
    }

    internal sealed class GridMenuPresenter : UIPresenter
    {
        private readonly GridMenu _view;
        private readonly GridUiApplication _app;
        internal GridMenuPresenter(GridMenu view, GridUiApplication app) { _view = view; _app = app; }
        public override void Bind()
        {
            _app.ApplyFont(_view);
            ControlId.Assign(_view.single, "GridMenu.Single");
            ControlId.Assign(_view.online, "GridMenu.Online");
            _view.single.onClick.AddListener(Single);
            _view.online.onClick.AddListener(Online);
        }
        public override void Resume() { }
        public override void Suspend() { }
        public override void Unbind()
        {
            if (_view == null) { return; }
            _view.single.onClick.RemoveListener(Single);
            _view.online.onClick.RemoveListener(Online);
        }
        private void Single() => _app.Navigate("GridGameSingle");
        private void Online() => _app.Navigate("GridGameRemote");
    }
}
