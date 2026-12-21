#nullable enable
using AiNative.UnityCore.Input.UI;
using AiNative.UnityCore.UI;
using AiNative.Unity.Localization;
using UnityEngine.UI;
using UnityEngine;
using Cysharp.Threading.Tasks;

namespace AiNative.Examples.GridGame.Play
{
    internal sealed class GridHudPresenter : UIPresenter
    {
        private readonly StaticLabels _labels = new();
        private readonly GridHud _view;
        private readonly GridHudModel _model;
        private readonly GridUiApplication _app;
        internal GridHudPresenter(GridHud view, GridHudModel model, GridUiApplication app)
        { _view = view; _model = model; _app = app; }
        private void Back()
        {
            if (_model.Connected && _model.Board != null) { _model.Board.ReturnToMenu(); }
        }

        private void Save()
        {
            if (_model.Connected && _model.Board != null)
            { _model.Board.SaveOrRetryAsync().AsUniTask().Forget(Debug.LogException); }
        }

        private void Load()
        {
            if (_model.Connected && _model.Board != null)
            {
                if (_model.Board.CanDiscard) { _model.Board.DiscardAndLeave(); }
                else { _model.Board.LoadTurnAsync().AsUniTask().Forget(Debug.LogException); }
            }
        }
        public override void Bind()
        {
            if (_model.Board != null)
            {
                _view.InstallSaveButtons();
                _view.Save.onClick.AddListener(Save);
                _view.Load.onClick.AddListener(Load);
            }
            ControlId.Assign(_view.back, "GridHud.Back");
            ControlId.Assign(_view.EndTurn, "GridHud.EndTurn");
            ControlId.Assign(_view.Restart, "GridHud.Restart");
            _view.back.onClick.AddListener(Back);
            _view.EndTurn.onClick.AddListener(_model.EndTurn);
            _view.Restart.onClick.AddListener(_model.Restart);
        }
        public override void Resume() { _model.Changed += Refresh; BindLabels(); _app.Language.Changed += Translate; Translate(); }
        public override void Suspend() { _model.Changed -= Refresh; _labels.Clear(); _app.Language.Changed -= Translate; }

        private void BindLabels()
        {
            _labels.Bind(_app.Language, _view.back, TextKeys.Back);
            _labels.Bind(_app.Language, _view.EndTurn, TextKeys.EndTurn);
            _labels.Bind(_app.Language, _view.Restart, TextKeys.Restart);
        }

        private void Translate()
        {
            var language = _app.Language;
            language.ApplyFont(_view);
            Refresh();
        }
        public override void Unbind()
        {
            Suspend();
            if (_view == null) { return; }
            if (_view.Save != null) { _view.Save.onClick.RemoveListener(Save); }
            if (_view.Load != null) { _view.Load.onClick.RemoveListener(Load); }
            _view.back.onClick.RemoveListener(Back);
            _view.EndTurn.onClick.RemoveListener(_model.EndTurn);
            _view.Restart.onClick.RemoveListener(_model.Restart);
        }
        private void Refresh()
        {
            if (_view == null) { return; }
            if (_model.Frame != null)
            { _view.Show(_app.Language, _model.Frame, _model.Selected, _model.Feedback, _model.Settled); }
            else { _view.ShowFailure(_model.Feedback); }
            _view.SetConnected(_model.Connected && _model.Ready);
            if (_model.Board != null)
            { _view.ShowSave(_model.Board, _app.Language.Current == "en", _model.Connected && _model.Ready && _model.Settled); }
        }
    }
}
