#nullable enable
using AiNative.Physics.Jolt;
using AiNative.Save;
using System;
using AiNative.Unity.Multiplayer;
using AiNative.UnityCore.UI;
using AiNative.UnityCore.Input.UI;
using AiNative.Unity.Localization;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.UI;

namespace AiNative.Examples.PhysicsPlay
{
    internal sealed class SandboxFrontPresenter : UIPresenter
    {
        private readonly StaticLabels _labels = new();
        private readonly SandboxFrontView _view;
        private readonly SandboxFrontend _game;
        private readonly SandboxApplication _app;
        private readonly System.Collections.Generic.List<System.Action> _unbind = new();
        private string _error = "";
        private bool _writing, _bound;
        private GameLanguage Language => _app.Language;
        private Button _languageButton = null!;
        private long _shownRevision = -1;
        private Text _jumpLabel = null!, _autoLabel = null!;
        private Text _arenaPredictionLabel = null!;
        private long? _shownClientFrame, _shownServerFrame, _shownInputTarget;
        private double? _shownRoundTrip;
        private bool _shownTimeout;
        private enum Confirmation { None, Leave, Kickoff }
        private Confirmation _confirmation;
        private SandboxRemoteSession Session => _game.Session;

        internal SandboxFrontPresenter(SandboxFrontView view, SandboxFrontend game, SandboxApplication app)
        {
            _view = view;
            _game = game;
            _app = app;
        }

        public override void Bind()
        {
            _bound = true;
            _game.Stick = _view.stick;
            ControlId.Assign(_view.single, "MainMenu.StartButton");
            ControlId.Assign(_view.online, "MainMenu.OnlineButton");
            ControlId.Assign(_view.arenaJump, "Battle.JumpButton");
            ControlId.Assign(_view.stick, "Battle.MoveJoystick");
            ControlId.Assign(_view.arenaLeave, "Battle.ExitButton");
            ControlId.Assign(_view.confirm, "ExitConfirm.ConfirmButton");
            ControlId.Assign(_view.cancel, "ExitConfirm.CancelButton");
            _view.single.gameObject.SetActive(JoltWorldFactory.SupportsPrediction);
            _view.stick.InputInterrupted += _game.ReleaseStick;
            _languageButton = LanguageButton.Create(_view.online);
            var rect = (RectTransform)_languageButton.transform;
            rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(1, 1);
            rect.sizeDelta = new Vector2(108, 36);
            rect.anchoredPosition = new Vector2(-30, -28);
            ControlId.Assign(_languageButton, "MainMenu.Language");
            Listen(_languageButton, Language.SelectNext);
            _jumpLabel = _view.arenaJump.GetComponentInChildren<Text>(true);
            _autoLabel = _view.arenaAuto.GetComponentInChildren<Text>(true);
            _arenaPredictionLabel = _view.arenaPrediction.GetComponentInChildren<Text>(true);
            _view.AddSaveControls();
            Listen(_view.Save, _game.RequestManualSave);
            Listen(_view.RetryOpen, () => _game.RetryOpenAsync().AsUniTask().Forget(Debug.LogException));
            Listen(_view.Resume, () => _game.ContinueAsync().AsUniTask().Forget(Debug.LogException));
            Listen(_view.Manual, () => _game.ResumeMatchAsync().AsUniTask().Forget(Debug.LogException));
            Listen(_view.Kickoff, () => Ask(Confirmation.Kickoff));
            Listen(_view.Discard, _game.DiscardAndLeave);
            Listen(_view.single, _game.Single);
            Listen(_view.online, () => { _error = ""; _game.Online(); });
            Listen(_view.back, _game.Menu);
            Listen(_view.connect, Connect);
            Listen(_view.disconnect, Disconnect);
            Listen(_view.create, () => Run(Session.CreateRoomAsync).Forget());
            Listen(_view.join, Join);
            Listen(_view.copy, () => GUIUtility.systemCopyBuffer = RoomCode);
            Listen(_view.leaveLobby, () => Ask(Confirmation.Leave));
            Listen(_view.arenaJump, _game.RequestJump);
            Listen(_view.arenaAuto, () => { _game.SetAutomaticInput(!_game.AutomaticInput); Refresh(); });
            Listen(_view.arenaNetwork, () => _view.arenaNetworkPanel.SetActive(!_view.arenaNetworkPanel.activeSelf));
            Listen(_view.arenaLeave, () => Ask(Confirmation.Leave));
            Listen(_view.startMatch, () => Run(Session.StartMatchAsync).Forget());
            Listen(_view.arenaPrediction, () => { Session.SetPredictionEnabled(!Session.PredictionEnabled); Refresh(); });
            Listen(_view.confirm, Confirm);
            Listen(_view.cancel, () => Ask(Confirmation.None));
            Listen(_view.arenaDownlink, SetDownlink);
            Listen(_view.arenaDelay, SetDelay);
            Listen(_view.arenaJitter, SetJitter);
            Listen(_view.lobbyDownlink, SetDownlink);
            Listen(_view.lobbyDelay, SetDelay);
            Listen(_view.lobbyJitter, SetJitter);
        }

        private void Listen(Button button, UnityEngine.Events.UnityAction action)
        {
            button.onClick.AddListener(action);
            _unbind.Add(() => button.onClick.RemoveListener(action));
        }

        private void Listen(Slider slider, UnityEngine.Events.UnityAction<float> action)
        {
            slider.onValueChanged.AddListener(action);
            _unbind.Add(() => slider.onValueChanged.RemoveListener(action));
        }

        public override void Resume()
        {
            _game.Changed += Refresh;
            _game.MatchUpdated += UpdateMatch;
            BindLabels();
            Language.Changed += Translate;
            Translate();
        }

        public override void Suspend()
        {
            _labels.Clear();
            Language.Changed -= Translate;
            _game.Changed -= Refresh;
            _game.MatchUpdated -= UpdateMatch;
            if (_view != null) { _game.SetAutomaticInput(false); }
        }

        private void BindLabels()
        {
            var title = _view.menu.transform.Find(_view.menu.name + " Title").GetComponent<Text>();
            title.rectTransform.sizeDelta = new Vector2(182, 48);
            _labels.Bind(Language, title, TextKeys.Title);
            _labels.Bind(Language, _view.single, TextKeys.Single);
            _labels.Bind(Language, _view.online, TextKeys.Online);
            _labels.Bind(Language, _view.back, TextKeys.Back);
            _labels.Bind(Language, _view.connect, TextKeys.Connect);
            _labels.Bind(Language, _view.disconnect, TextKeys.Disconnect);
            _labels.Bind(Language, _view.create, TextKeys.Create);
            _labels.Bind(Language, _view.join, TextKeys.Join);
            _labels.Bind(Language, _view.copy, TextKeys.Copy);
            _labels.Bind(Language, _view.startMatch, TextKeys.StartMatch);
            _labels.Bind(Language, _view.leaveLobby, TextKeys.Leave);
            _labels.Bind(Language, _view.arenaLeave, TextKeys.LeaveMatch);
            _labels.Bind(Language, _view.arenaNetwork, TextKeys.Network);
            _labels.Bind(Language, _view.confirm, TextKeys.Confirm);
            _labels.Bind(Language, _view.cancel, TextKeys.Cancel);
            var lobby = _view.lobby;
            _labels.Bind(Language, lobby.transform.Find(lobby.name + " Title").GetComponent<Text>(), TextKeys.Lobby);
            _labels.Bind(Language, lobby.transform.Find(lobby.name + " Server").GetComponent<Text>(), TextKeys.Server);
            _labels.Bind(Language, lobby.transform.Find(lobby.name + " CodeLabel").GetComponent<Text>(), TextKeys.RoomPrompt);
        }

        private void Translate()
        {
            Language.ApplyFont(_view);
            Language.ShowNext(_languageButton, TextKeys.LanguageName);
            Refresh();
        }

        private void UpdateMatch()
        {
            if (!_view.arena.activeInHierarchy) { return; }
            if (_game.OnlineMode)
            {
                // 客户端预测可在两次快照之间改变输入目标步。
                UpdateFrames();
                RefreshJump();
            }
            else if (_game.Local is { HudChanged: true }) { RefreshArena(""); }
        }

        private int _shownCooldown = -1;
        private long _jumpLanguage = -1;

        private void RefreshJump()
        {
            _view.arenaJump.interactable = _game.CanJump && !_game.AutomaticInput;
            int cooldown = _game.JumpCooldown;
            if (_shownCooldown == cooldown && _jumpLanguage == Language.Revision) { return; }
            _shownCooldown = cooldown;
            _jumpLanguage = Language.Revision;
            _jumpLabel.text = cooldown > 0 ? TextKeys.Cooldown(Language, cooldown) : Language[TextKeys.Jump];
        }

        private void UpdateFrames()
        {
            var client = _game.ClientFrame;
            var server = Session.Tick;
            var input = Session.ArenaInputTarget;
            var roundTrip = Session.RoundTripMilliseconds;
            bool timedOut = Session.LatencyProbeTimedOut;
            if (client == _shownClientFrame && server == _shownServerFrame && input == _shownInputTarget &&
                roundTrip == _shownRoundTrip && timedOut == _shownTimeout && Language.Revision == _shownRevision) { return; }
            _shownRevision = Language.Revision;
            _shownClientFrame = client;
            _shownServerFrame = server;
            _shownInputTarget = input;
            _shownRoundTrip = roundTrip;
            _shownTimeout = timedOut;
            string latency = Language[timedOut ? TextKeys.Timeout : TextKeys.Measuring];
            if (roundTrip.HasValue) { latency = $"{roundTrip.Value:F0} ms"; }
            _view.arenaFrames.text = TextKeys.Frames(Language, client, server, SignedDelta(client - server),
                input?.ToString() ?? "—", SignedDelta(input - server), latency);
        }

        private static string SignedDelta(long? difference) => difference?.ToString("+0;-0;0") ?? "—";

        public override void Unbind()
        {
            _bound = false;
            _game.Stick = null;
            if (_view != null) { _view.stick.InputInterrupted -= _game.ReleaseStick; }
            Suspend();
            if (_view != null) { foreach (var remove in _unbind) { remove(); } }
            _unbind.Clear();
        }

        private string RoomCode => RoomInvitation.Format("physics-sandbox", Session.ControlEpoch!, Session.RoomId!);
        private void SetJitter(float value)
        {
            Session.SimulatedLatency.JitterMilliseconds = Mathf.RoundToInt(value) * 10;
            Refresh();
        }

        private void SetDownlink(float value)
        {
            Session.SimulatedLatency.DownlinkMilliseconds = Mathf.RoundToInt(value) * 10;
            Refresh();
        }
        private void SetDelay(float value)
        {
            Session.SimulatedLatency.UplinkMilliseconds = Mathf.RoundToInt(value) * 10;
            Refresh();
        }
        private void Disconnect() => Run(Session.DisconnectAsync).Forget();
        private void Connect()
        {
            if (!RoomEndpoint.TryParse(_view.host.text, _view.port.text, out string host, out int port))
            { Fail(TextKeys.InvalidEndpoint); return; }
            Run(() => Session.ConnectAsync(host, port)).Forget();
        }

        private void Join()
        {
            if (!RoomInvitation.TryParse(_view.code.text, "physics-sandbox", out string epoch, out string roomId))
            { Fail(TextKeys.InvalidCode); return; }
            Run(() => Session.JoinRoomAsync(epoch, roomId)).Forget();
        }

        private void Ask(Confirmation confirmation)
        {
            if (confirmation == Confirmation.Leave && _game.WaitingForManual) { return; }
            _confirmation = confirmation;
            Refresh();
        }
        private void Confirm()
        {
            var choice = _confirmation;
            if (choice == Confirmation.Leave && _game.Local != null)
            {
                _game.LeaveAfterSaving();
                return;
            }
            Ask(Confirmation.None);
            if (choice == Confirmation.Kickoff)
            {
                _game.ContinueAsync(restartAtKickoff: true).AsUniTask().Forget(Debug.LogException);
                return;
            }
            if (choice != Confirmation.Leave) { return; }
            Run(Session.LeaveRoomAsync).Forget();
        }
        private void Fail(string message) { _error = message; Refresh(); }

        private async UniTask Run(Func<UniTask> action)
        {
            if (_writing || !_bound) { return; }
            _writing = true;
            _error = "";
            try { await action(); }
            catch (Exception error) { _error = error.Message; }
            finally { _writing = false; if (_bound) { Refresh(); } }
        }

        private void Refresh()
        {
            bool online = _game.OnlineMode;
            bool local = _game.Local != null;
            _view.menu.SetActive(!online && !local && _confirmation != Confirmation.Kickoff);
            bool room = online && Session.RoomId != null;
            bool arena = local || (room && Session.Welcomed && Session.HasBaseline && Session.ArenaMatch &&
                (Session.Status == "Running" || Session.Status == "Finished"));
            if (!local && (!room || !Session.Welcomed) && _confirmation != Confirmation.Kickoff)
            { _confirmation = Confirmation.None; }
            bool dialog = _confirmation != Confirmation.None;
            _game.SetInputBlock(dialog ? "ExitConfirm" : !arena || !_game.CanSteer ? "InactiveArena" : null);
            _view.lobby.SetActive(online && !arena && !dialog);
            _view.arena.SetActive(arena && !dialog);
            if (!arena || dialog || !_game.CanSteer) { _game.SetAutomaticInput(false); }
            if (!arena || dialog || !online) { _view.arenaNetworkPanel.SetActive(false); }
            _view.arenaNetwork.gameObject.SetActive(online);
            _view.arenaPrediction.gameObject.SetActive(online);
            _view.arenaFrames.gameObject.SetActive(online);
            _view.dialog.SetActive(dialog);
            _view.question.text = Language[arena ? TextKeys.ExitQuestion : TextKeys.LeaveQuestion];
            RefreshSaves(online, local);
            if (local) { RefreshArena(""); }
            if (!online) { return; }
            bool ready = !Session.Busy && !_writing;
            bool connected = Session.Welcomed;
            _view.connect.interactable = _view.host.interactable = _view.port.interactable = ready && !connected;
            _view.disconnect.interactable = ready && connected;
            _view.back.interactable = ready && !room;
            _view.code.interactable = _view.create.interactable = _view.join.interactable = ready && connected && !room;
            _view.copy.interactable = room;
            bool hostWaiting = connected && room && Session.Seat == 0 && Session.Status == "WaitingForPlayers";
            _view.startMatch.gameObject.SetActive(hostWaiting);
            _view.startMatch.interactable = Session.CanStartMatch && !_writing;
            _view.join.gameObject.SetActive(!hostWaiting);
            _view.leaveLobby.interactable = ready && connected && room;
            string problem = Explain(_error.Length > 0 ? _error : Session.LastError);
            string uplink = Session.UplinkMilliseconds is long ms ? TextKeys.Uplink(Language, ms) : Language[TextKeys.NoUplink];
            _view.lobbyUplink.text = connected ? uplink : "";
            _view.lobbyDelay.SetValueWithoutNotify(Session.SimulatedLatency.UplinkMilliseconds / 10);
            _view.arenaDelay.SetValueWithoutNotify(Session.SimulatedLatency.UplinkMilliseconds / 10);
            _view.arenaDownlink.SetValueWithoutNotify(Session.SimulatedLatency.DownlinkMilliseconds / 10);
            _view.lobbyDownlink.SetValueWithoutNotify(Session.SimulatedLatency.DownlinkMilliseconds / 10);
            _view.arenaJitter.SetValueWithoutNotify(Session.SimulatedLatency.JitterMilliseconds / 10);
            _view.lobbyJitter.SetValueWithoutNotify(Session.SimulatedLatency.JitterMilliseconds / 10);
            _view.arenaJitterLabel.text = _view.lobbyJitterLabel.text = TextKeys.Jitter(Language, Session.SimulatedLatency.JitterMilliseconds);
            _view.arenaDownlinkLabel.text = _view.lobbyDownlinkLabel.text = TextKeys.DownlinkDelay(Language, Session.SimulatedLatency.DownlinkMilliseconds);
            _view.arenaDelayLabel.text = _view.lobbyDelayLabel.text = TextKeys.UplinkDelay(Language, Session.SimulatedLatency.UplinkMilliseconds);
            _view.status.text = problem.Length > 0 ? problem : !connected ? Language[room ? TextKeys.Reconnect : TextKeys.Offline] :
                !room ? Language[TextKeys.Connected] : Session.Status == "WaitingForReconnect" ? Language[TextKeys.WaitingForReconnect] :
                TextKeys.Ready(Language, Session.ReadyPlayerCount, Session.PlayerCount);
            _view.room.text = room ? RoomCode : "";
            if (arena) { RefreshArena(problem); }
        }

        private void RefreshSaves(bool online, bool local)
        {
            bool en = Language.Current == "en";
            bool missing = _app.Saves.Current == null;
            _view.RetryOpen.gameObject.SetActive(missing);
            _view.RetryOpen.interactable = !_game.Loading;
            _view.RetryOpen.GetComponentInChildren<Text>(true).text = en ? "Retry opening" : "重试打开档案";
            _view.Resume.gameObject.SetActive(!missing);
            bool resume = _game.HasContinue && !_game.Loading && JoltWorldFactory.SupportsPrediction;
            _view.Resume.interactable = _view.Kickoff.interactable = resume;
            _view.Manual.interactable = _game.HasManual && !_game.Loading && JoltWorldFactory.SupportsPrediction;
            _view.single.interactable = _view.online.interactable = !_game.Loading;
            _view.Save.gameObject.SetActive(local);
            _view.Save.interactable = !_game.SaveBusy;
            _view.SaveStatus.gameObject.SetActive(local);
            _view.Resume.GetComponentInChildren<Text>(true).text = en ? "Continue" : "继续游戏";
            _view.Manual.GetComponentInChildren<Text>(true).text = en ? "Load save" : "读取手动档";
            _view.Kickoff.GetComponentInChildren<Text>(true).text = en ? "Restart from kickoff" : "按原种子重新开球";
            _view.Save.GetComponentInChildren<Text>(true).text = missing || _game.HasPendingPosition || _game.HasFailedPoint ? (en ? "Retry" : "重试") :
                (en ? "Save" : "保存");
            _view.confirm.interactable = _view.cancel.interactable = !_game.ExitPending;
            bool discard = local && _game.CanDiscard && !_game.SaveBusy;
            _view.Discard.gameObject.SetActive(discard);
            _view.Discard.GetComponentInChildren<Text>(true).text = en ? "Discard and leave" : "放弃未保存进度并离开";
            ((RectTransform)_view.dialog.transform).sizeDelta = new Vector2(390, discard ? 210 : 160);
            if (online) { return; }
            string status = _game.LastSaveStatus switch
            {
                SaveStatus.Success => "",
                SaveStatus.Busy => en ? "Waiting for pending input" : "等待已提交的输入执行",
                SaveStatus.Incompatible => en ? "Different game build or rules" : "游戏版本或配置不兼容",
                SaveStatus.InsufficientSpace => en ? "Storage full" : "空间不足",
                SaveStatus.OutcomeUnknown => en ? "Save needs verification" : "保存结果待核对",
                SaveStatus.Conflict => en ? "Save changed" : "存档已变化",
                _ => en ? "Save unavailable" : "存档暂不可用"
            };
            if (_game.SaveBusy) { status = en ? "Please wait…" : "处理中…"; }
            else if (_game.HasPendingPosition) { status = en ? "Loaded · retry continue" : "已读取，请重试续玩位置"; }
            _view.MenuStatus.text = missing && status.Length == 0 ? (en ? "Storage unavailable" : "存储暂不可用") : status;
            _view.SaveStatus.text = status.Length == 0 && _game.PublishedTick is long tick ?
                (en ? "Saved at tick " : "已保存到步数 ") + tick : status;
            if (_confirmation == Confirmation.Kickoff)
            {
                _view.question.text = en ? "Restart with the same seed? Match progress will reset." :
                    "使用原种子重新开球？本次从开场开始，不恢复比赛进度。";
            }
            else if (_game.ExitPending) { _view.question.text = en ? "Saving match…" : "正在保存球赛…"; }
            else if (local && _game.LastSaveStatus != SaveStatus.Success)
            { _view.question.text = status + (en ? " · Confirm to retry" : "，确认重试"); }
        }

        private void RefreshArena(string problem)
        {
            var local = _game.Local;
            if (local == null) { UpdateFrames(); }
            var players = local?.Seats ?? Session.MotionFrame!.Players;
            int? winner = local != null ? (local.State.OutcomeTick.HasValue ? local.State.WinnerSeat : (int?)null)
                : Session.MotionFrame!.HasWinnerSeat ? Session.MotionFrame.WinnerSeat : (int?)null;
            int? mine = local != null ? 0 : Session.Seat;
            var seats = _view.lives;
            int visible = 0;
            int alive = 0;
            foreach (var player in players)
            {
                if (player.Lives > 0) { alive++; }
                var label = seats[player.Seat];
                visible |= 1 << player.Seat;
                label.color = SandboxDisplay.PlayerColor(player.Seat);
                int number = player.Seat + 1;
                string name = mine == player.Seat ? TextKeys.Me(Language, number) :
                    local != null ? TextKeys.Bot(Language, number) : TextKeys.Other(Language, number);
                label.text = player.Lives > 0 ? TextKeys.Lives(Language, name, player.Lives) :
                    TextKeys.Eliminated(Language, name);
            }
            for (int i = 0; i < seats.Length; i++) { seats[i].gameObject.SetActive((visible & (1 << i)) != 0); }
            string status = winner.HasValue ? winner.Value < 0 ? Language[TextKeys.Draw] : TextKeys.Winner(Language, winner.Value + 1) :
                alive <= 1 ? Language[TextKeys.WaitingResult] : !_game.CanSteer ? Language[TextKeys.Spectating] :
                Language[local != null ? TextKeys.LocalMatch : TextKeys.OnlineMatch];
            _view.arenaStatus.text = problem.Length != 0 ? problem : status;
            _view.stick.gameObject.SetActive(_game.CanSteer && alive > 1);
            RefreshJump();
            _view.arenaAuto.interactable = _game.CanSteer;
            _autoLabel.text = Language[_game.AutomaticInput ? TextKeys.StopAuto : TextKeys.Auto];
            if (local == null) { _arenaPredictionLabel.text = Language[!JoltWorldFactory.SupportsPrediction ?
                TextKeys.ServerSync : Session.PredictionEnabled ? TextKeys.PredictionOn : TextKeys.PredictionOff]; }
            _view.arenaPrediction.interactable = JoltWorldFactory.SupportsPrediction;
            _view.arenaLeave.interactable = local != null ? !_game.Loading && !_game.WaitingForManual :
                !_writing && !Session.Busy;
        }

        private string Explain(string? code) => code switch
        {
            null => "",
            TextKeys.InvalidCode => Language[TextKeys.InvalidCode],
            TextKeys.InvalidEndpoint => Language[TextKeys.InvalidEndpoint],
            "PlayerLeft" => Language[TextKeys.PlayerLeft],
            "ReconnectTimeout" => Language[TextKeys.ReconnectTimeout],
            "HostOnly" => Language[TextKeys.HostOnly],
            "RoomFull" => Language[TextKeys.RoomFull],
            "RoomNotFound" or "RoomLost" => Language[TextKeys.RoomNotFound],
            "ConnectFailed" => Language[TextKeys.ConnectFailed],
            _ => code
        };
    }
}
