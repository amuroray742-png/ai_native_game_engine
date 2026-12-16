using AiNative.UnityCore.Input.UI;
using AiNative.Unity.Localization;
using AiNative.UnityCore.UI;
using UnityEngine;
using UnityEngine.UI;
using AiNative.Save;
using Cysharp.Threading.Tasks;

namespace AiNative.Examples.GridGame.Play
{
    public sealed class GridMenu : UIView
    {
        [SerializeField] internal Button single;
        [SerializeField] internal Button online;
        internal Button Profiles { get; set; }
        internal Button Continue { get; set; }
        internal Text SaveStatus { get; set; }

        internal static void Place(Component component, float left, float bottom, float right, float top)
        {
            var rect = (RectTransform)component.transform;
            rect.anchorMin = new Vector2(left, bottom);
            rect.anchorMax = new Vector2(right, top);
            rect.offsetMin = rect.offsetMax = Vector2.zero;
        }

        internal static Button AddButton(Button style, string id, float left, float bottom, float right, float top)
        {
            Button button = LanguageButton.Create(style);
            button.name = id;
            ControlId.Assign(button, id);
            Place(button, left, bottom, right, top);
            return button;
        }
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
            GridMenu.Place(_view.single, .085f, .23f, .55f, .39f);
            GridMenu.Place(_view.online, .085f, .05f, .55f, .21f);
            _view.Continue = GridMenu.AddButton(_view.single, "GridMenu.Continue", .085f, .41f, .55f, .57f);
            _view.Profiles = GridMenu.AddButton(_view.online, "GridMenu.Profile", .61f, .05f, .94f, .21f);
            var status = new GameObject("Profile status", typeof(RectTransform), typeof(Text)).GetComponent<Text>();
            status.transform.SetParent(title.parent, false);
            GridMenu.Place(status, .61f, .23f, .94f, .39f);
            GridMenu.Place(title.parent.Find("Board motif"), .69f, .42f, .88f, .67f);
            status.fontSize = 17;
            status.raycastTarget = false;
            status.alignment = TextAnchor.MiddleCenter;
            _view.SaveStatus = status;
            _view.Continue.onClick.AddListener(_app.ContinueGame);
            _view.Profiles.onClick.AddListener(ChangeProfile);
            _view.single.onClick.AddListener(Single);
            _view.online.onClick.AddListener(Online);
        }
        public override void Resume() { BindLabels(); _app.ProfileChanged += Refresh; _app.Language.Changed += Translate; Translate(); }
        public override void Suspend() { _labels.Clear(); _app.ProfileChanged -= Refresh; _app.Language.Changed -= Translate; }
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
            Refresh();
        }

        private void ChangeProfile() => _app.ChangeOrRetryAsync().AsUniTask().Forget(Debug.LogException);

        private void Refresh()
        {
            if (_view == null) { return; }
            bool en = _app.Language.Current == "en";
            bool guest = _app.Player?.Image.ProfileId == "guest";
            bool error = _app.ProfileStatus != SaveStatus.Success;
            _view.Continue.interactable = !_app.Switching && _app.Player?.ContinuePoint != null;
            _view.single.interactable = _view.online.interactable = _view.Profiles.interactable = !_app.Switching;
            _language.interactable = !_app.Switching && (_app.Player != null || !_app.SaveProfilesEnabled);
            _view.Continue.GetComponentInChildren<Text>().text = en ? "Continue" : "继续游戏";
            _view.Profiles.GetComponentInChildren<Text>().text = error ? (en ? "Retry" : "重试") :
                guest ? (en ? "Use default" : "切换到默认档") : (en ? "Use guest" : "切换到访客档");
            _view.SaveStatus.text = _app.Switching ? (en ? "Opening…" : "切换中…") :
                error ? GridText.SaveError(_app.ProfileStatus, en) :
                guest ? (en ? "Guest" : "访客档案") : (en ? "Default" : "默认档案");
            _view.Profiles.interactable &= _app.SaveProfilesEnabled;
        }
        public override void Unbind()
        {
            Suspend();
            if (_view == null) { return; }
            _language.onClick.RemoveListener(_app.Language.SelectNext);
            _view.Continue.onClick.RemoveListener(_app.ContinueGame);
            _view.Profiles.onClick.RemoveListener(ChangeProfile);
            _view.single.onClick.RemoveListener(Single);
            _view.online.onClick.RemoveListener(Online);
        }
        private void Single() => _app.Navigate("GridGameSingle");
        private void Online() => _app.Navigate("GridGameRemote");
    }
}
