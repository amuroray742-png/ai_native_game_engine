#nullable enable
using System;
using System.Collections;
using AiNative.Unity.Multiplayer;
using AiNative.UnityCore.Input.UI;
using AiNative.UnityCore.UI;
using AiNative.Unity.Localization;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.UI;

namespace AiNative.Examples.GridGame.Play
{
    internal sealed class GridRemotePresenter : UIPresenter
    {
        private readonly StaticLabels _labels = new();
        private readonly GridRemoteView _view;
        private readonly GridRemoteController _game;
        private readonly GridUiApplication _app;
        private bool _expanded = true, _confirm, _returnAfterLeave, _waitingForLeave, _writing, _bound, _running;
        private IDisposable? _boardBlock;
        private Coroutine? _returnToLobby;
        private bool _autoReturnFailed;
        private string _error = "";

        internal GridRemotePresenter(GridRemoteView view, GridRemoteController game)
        {
            _view = view; _game = game; _app = game.Application;
        }
        public override void Bind()
        {
            ControlId.Assign(_view.connect, "GridRemote.Connect");
            ControlId.Assign(_view.create, "GridRemote.Create");
            ControlId.Assign(_view.join, "GridRemote.Join");
            ControlId.Assign(_view.endTurn, "GridRemote.EndTurn");
            ControlId.Assign(_view.back, "GridRemote.Back");
            ControlId.Assign(_view.cancel, "GridRemote.Cancel");
            ControlId.Assign(_view.confirm, "GridRemote.Confirm");
            _bound = true;
            _view.details.onClick.AddListener(Toggle);
            _view.endTurn.onClick.AddListener(_game.EndTurn);
            _view.back.onClick.AddListener(Back);
            _view.connect.onClick.AddListener(Connect);
            _view.disconnect.onClick.AddListener(Disconnect);
            _view.create.onClick.AddListener(Create);
            _view.join.onClick.AddListener(Join);
            _view.copy.onClick.AddListener(Copy);
            _view.leave.onClick.AddListener(Leave);
            _view.confirm.onClick.AddListener(Confirm);
            _view.cancel.onClick.AddListener(Cancel);
        }
        public override void Resume() { _game.Changed += Refresh; BindLabels(); _app.Language.Changed += Translate; Translate(); }

        private void BindLabels()
        {
            _labels.Bind(_app.Language, _view.details, TextKeys.Settings);
            _labels.Bind(_app.Language, _view.back, TextKeys.Back);
            _labels.Bind(_app.Language, _view.endTurn, TextKeys.EndTurn);
            _labels.Bind(_app.Language, _view.connect, TextKeys.Connect);
            _labels.Bind(_app.Language, _view.disconnect, TextKeys.Disconnect);
            _labels.Bind(_app.Language, _view.create, TextKeys.Create);
            _labels.Bind(_app.Language, _view.join, TextKeys.Join);
            _labels.Bind(_app.Language, _view.copy, TextKeys.Copy);
            _labels.Bind(_app.Language, _view.leave, TextKeys.Leave);
            _labels.Bind(_app.Language, _view.confirm, TextKeys.Confirm);
            _labels.Bind(_app.Language, _view.cancel, TextKeys.Cancel);
            _labels.Bind(_app.Language, _view.form.transform.Find("Gateway label").GetComponent<Text>(), TextKeys.Server);
            _labels.Bind(_app.Language, _view.form.transform.Find("Port label").GetComponent<Text>(), TextKeys.Port);
        }

        private void Translate()
        {
            var language = _app.Language;
            language.ApplyFont(_view);
            ((Text)_view.host.placeholder).text = language[TextKeys.Server];
            ((Text)_view.port.placeholder).text = language[TextKeys.Port];
            ((Text)_view.code.placeholder).text = language[TextKeys.RoomPrompt];
            Refresh();
        }
        public override void Suspend()
        {
            _game.Changed -= Refresh;
            _labels.Clear();
            _app.Language.Changed -= Translate;
            _boardBlock?.Dispose();
            _boardBlock = null;
            CancelResultReturn();
        }
        public override void Unbind()
        {
            Suspend();
            _bound = false;
            if (_view == null) { return; }
            _view.details.onClick.RemoveListener(Toggle);
            _view.endTurn.onClick.RemoveListener(_game.EndTurn);
            _view.back.onClick.RemoveListener(Back);
            _view.connect.onClick.RemoveListener(Connect);
            _view.disconnect.onClick.RemoveListener(Disconnect);
            _view.create.onClick.RemoveListener(Create);
            _view.join.onClick.RemoveListener(Join);
            _view.copy.onClick.RemoveListener(Copy);
            _view.leave.onClick.RemoveListener(Leave);
            _view.confirm.onClick.RemoveListener(Confirm);
            _view.cancel.onClick.RemoveListener(Cancel);
        }
        private void Toggle() { _expanded = !_expanded; Refresh(); }
        private void Cancel()
        {
            bool fromBack = _returnAfterLeave;
            _confirm = false; _returnAfterLeave = false; Refresh();
            (fromBack ? _view.back : _view.leave).Select();
        }
        private void Back()
        {
            if (_game.Session?.RoomId == null) { _app.Navigate("GridGame"); return; }
            AskLeave(true);
        }
        private void Leave() => AskLeave(false);
        private void AskLeave(bool returnToMenu)
        {
            if (!_game.Session.Welcomed)
            { _error = TextKeys.ReconnectFirst; _expanded = true; Refresh(); return; }
            _confirm = true; _returnAfterLeave = returnToMenu; Refresh();
            _view.cancel.Select();
        }
        private void Confirm()
        {
            if (!_confirm || _waitingForLeave) { return; }
            RequestLeave();
        }
        private void RequestLeave()
        {
            _confirm = false; _waitingForLeave = true;
            Run(() => _game.Session.LeaveRoomAsync()).Forget();
        }
        private IEnumerator ReturnToLobbyAfterWin()
        {
            yield return new WaitForSecondsRealtime(GridUiApplication.ResultDisplaySeconds);
            while (_game.Session.Busy || _writing) { yield return null; }
            RequestLeave();
        }
        private void CancelResultReturn()
        {
            if (_returnToLobby == null) { return; }
            if (_game != null) { _game.StopCoroutine(_returnToLobby); }
            _returnToLobby = null;
        }
        private void Connect()
        {
            if (!RoomEndpoint.TryParse(_view.host.text, _view.port.text, out string host, out int port))
            { _error = TextKeys.InvalidEndpoint; Refresh(); return; }
            Run(() => _game.Session.ConnectAsync(host, port)).Forget();
        }
        private void Disconnect() => Run(() => _game.Session.DisconnectAsync()).Forget();
        private void Create() => Run(() => _game.Session.CreateRoomAsync()).Forget();
        private void Copy() => GUIUtility.systemCopyBuffer = RoomCode();
        private string RoomCode() => RoomInvitation.Format(null, _game.Session.ControlEpoch!, _game.Session.RoomId!);
        private void Join()
        {
            if (!RoomInvitation.TryParse(_view.code.text, null, out string epoch, out string roomId))
            { _error = TextKeys.InvalidCode; Refresh(); return; }
            Run(() => _game.Session.JoinRoomAsync(epoch, roomId)).Forget();
        }
        private async UniTask Run(Func<UniTask> action)
        {
            if (_writing) { return; }
            _writing = true; _error = "";
            try { await action(); }
            catch (Exception error)
            {
                if (_bound) { _error = _game.Session?.LastError ?? error.Message; }
            }
            finally { _writing = false; if (_bound) { Refresh(); } }
        }
        private void Refresh()
        {
            var s = _game.Session;
            bool online = s?.Welcomed == true, inRoom = s?.RoomId != null;
            bool available = s != null && !s.Busy && !_writing;
            bool showResult = online && s!.HasBaseline && s.Status == "Finished" && _game.ShowsWinner;
            if (!showResult) { _autoReturnFailed = false; CancelResultReturn(); }
            if (_waitingForLeave && available)
            {
                _waitingForLeave = false;
                _expanded = true;
                if (!inRoom && _returnAfterLeave) { _returnAfterLeave = false; _app.Navigate("GridGame"); return; }
                if (showResult && inRoom) { _autoReturnFailed = true; CancelResultReturn(); }
            }
            bool autoReturn = showResult && !_autoReturnFailed;
            if (autoReturn && !_waitingForLeave && _returnToLobby == null)
            {
                _confirm = false;
                _returnAfterLeave = false;
                _returnToLobby = _game.StartCoroutine(ReturnToLobbyAfterWin());
            }
            bool running = s?.Status == "Running" && s.HasBaseline;
            if (_running != running) { _expanded = !running && s?.Status != "Finished"; _running = running; }
            if (!inRoom) { _confirm = false; }
            var language = _app.Language;
            _view.turn.text = _game.TurnText;
            _view.counters.text = autoReturn ? language[TextKeys.ReturningLobby] :
                _autoReturnFailed ? language[TextKeys.ManualLeave] : _game.Counters;
            string state = !online ? language[TextKeys.Offline] : !inRoom ? language[TextKeys.Connected] :
                TextKeys.SideStatus(language, s!.Seat == 0 ? "A" : "B", GridText.Status(language, s.Status));
            string error = GridText.Feedback(language, _error.Length > 0 ? _error : s?.LastError ?? _game.DisplayError);
            if (s?.EndReason != null) { state += " · " + GridText.EndReason(language, s.EndReason); }
            _view.status.text = error.Length > 0 ? error : state;
            _view.details.transform.parent.gameObject.SetActive(!_confirm);
            _view.endTurn.gameObject.SetActive(!_confirm);
            _view.form.SetActive(_expanded && !_confirm);
            if (_confirm || _waitingForLeave) { _boardBlock ??= _app.Controls.UI.Block("ExitConfirm", "Board"); }
            else { _boardBlock?.Dispose(); _boardBlock = null; }
            _view.confirmation.SetActive(_confirm);
            _view.question.text = language[s?.Status == "Finished" ? TextKeys.LeaveFinished : TextKeys.LeaveActive];
            _view.room.text = inRoom ? RoomCode() : "";
            _view.endTurn.interactable = _game.CanAct && !_writing && !_confirm;
            _view.back.interactable = available && !_waitingForLeave && !autoReturn;
            _view.connect.interactable = available && !online;
            _view.disconnect.interactable = available && online;
            _view.host.interactable = _view.port.interactable = available && !online;
            _view.code.interactable = available && online && !inRoom;
            _view.create.interactable = _view.join.interactable = available && online && !inRoom;
            _view.copy.interactable = inRoom;
            _view.leave.interactable = available && online && inRoom && !autoReturn;
        }
    }
}
