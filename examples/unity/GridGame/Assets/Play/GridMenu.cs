using AiNative.UnityCore.Input.UI;
using AiNative.Unity.Localization;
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
        private readonly StaticLabels _labels = new();
        private readonly GridMenu _view;
        private Button _language;
        private readonly GridUiApplication _app;
        internal GridMenuPresenter(GridMenu view, GridUiApplication app) { _view = view; _app = app; }
        public override void Bind()
        {
            _language = LanguageButton.Create(_view.online);
            var rect = (RectTransform)_language.transform;
            rect.anchorMin = new Vector2(.65f, .73f);
            rect.anchorMax = new Vector2(.91f, .86f);
            rect.offsetMin = rect.offsetMax = Vector2.zero;
            var title = (RectTransform)_view.single.transform.parent.Find("Title");
            title.anchorMax = new Vector2(.62f, title.anchorMax.y);
            ControlId.Assign(_language, "GridMenu.Language");
            _language.onClick.AddListener(_app.Language.SelectNext);
            ControlId.Assign(_view.single, "GridMenu.Single");
            ControlId.Assign(_view.online, "GridMenu.Online");
            _view.single.onClick.AddListener(Single);
            _view.online.onClick.AddListener(Online);
        }
        public override void Resume() { BindLabels(); _app.Language.Changed += Translate; Translate(); }
        public override void Suspend() { _labels.Clear(); _app.Language.Changed -= Translate; }
        private void BindLabels()
        {
            _labels.Bind(_app.Language, _view.single.transform.parent.Find("Title").GetComponent<Text>(), TextKeys.Title);
            _labels.Bind(_app.Language, _view.single, TextKeys.Single);
            _labels.Bind(_app.Language, _view.online, TextKeys.Online);
        }

        private void Translate()
        {
            GameLanguage language = _app.Language;
            language.ApplyFont(_view);
            language.ShowNext(_language, TextKeys.LanguageName);
        }
        public override void Unbind()
        {
            Suspend();
            if (_view == null) { return; }
            _language.onClick.RemoveListener(_app.Language.SelectNext);
            _view.single.onClick.RemoveListener(Single);
            _view.online.onClick.RemoveListener(Online);
        }
        private void Single() => _app.Navigate("GridGameSingle");
        private void Online() => _app.Navigate("GridGameRemote");
    }
}
