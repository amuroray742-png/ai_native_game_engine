#nullable enable
using AiNative.Physics.Jolt;
using System;
using AiNative.Unity.Multiplayer;
using AiNative.UnityCore.UI;
using AiNative.Unity.Input.UI;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.UI;

namespace AiNative.Examples.PhysicsPlay
{
    internal sealed class SandboxFrontPresenter : UIPresenter
    {
        private readonly SandboxFrontView _view;
        private readonly SandboxFrontend _game;
        private readonly SandboxApplication _app;
        private readonly System.Collections.Generic.List<System.Action> _unbind = new();
        private string _error = "";
        private bool _writing, _bound;
        private Text _jumpLabel = null!, _autoLabel = null!;
        private Text _arenaPredictionLabel = null!;
        private long? _shownClientFrame, _shownServerFrame, _shownInputTarget;
        private double? _shownRoundTrip;
        private bool _shownTimeout;
        private enum Confirmation { None, Leave }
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
            _app.ApplyFont(_view);
            _jumpLabel = _view.arenaJump.GetComponentInChildren<Text>(true);
            _autoLabel = _view.arenaAuto.GetComponentInChildren<Text>(true);
            _arenaPredictionLabel = _view.arenaPrediction.GetComponentInChildren<Text>(true);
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
            Refresh();
        }

        public override void Suspend()
        {
            _game.Changed -= Refresh;
            _game.MatchUpdated -= UpdateMatch;
            if (_view != null) { _game.SetAutomaticInput(false); }
        }

        private void UpdateMatch()
        {
            if (!_view.arena.activeInHierarchy) { return; }
            if (_game.OnlineMode) { UpdateFrames(); }
            else if (_game.Local is { HudChanged: true }) { RefreshArena(""); }
        }

        private void UpdateFrames()
        {
            var client = _game.ClientFrame;
            var server = Session.Tick;
            var input = Session.ArenaInputTarget;
            var roundTrip = Session.RoundTripMilliseconds;
            bool timedOut = Session.LatencyProbeTimedOut;
            if (client == _shownClientFrame && server == _shownServerFrame && input == _shownInputTarget &&
                roundTrip == _shownRoundTrip && timedOut == _shownTimeout) { return; }
            _shownClientFrame = client;
            _shownServerFrame = server;
            _shownInputTarget = input;
            _shownRoundTrip = roundTrip;
            _shownTimeout = timedOut;
            string latency = timedOut ? "超时" : "测量中";
            if (roundTrip.HasValue) { latency = $"{roundTrip.Value:F0} ms"; }
            _view.arenaFrames.text = $"客户端帧 {client}    服务端帧（已收） {server}    帧差 {SignedDelta(client - server)}\n" +
                $"输入目标帧 {input?.ToString() ?? "—"}    输入帧差 {SignedDelta(input - server)}    我的往返延迟 {latency}";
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
            { Fail("请填写服务器地址和有效端口。"); return; }
            Run(() => Session.ConnectAsync(host, port)).Forget();
        }

        private void Join()
        {
            if (!RoomInvitation.TryParse(_view.code.text, "physics-sandbox", out string epoch, out string roomId))
            { Fail("请粘贴对方复制的完整房间码。"); return; }
            Run(() => Session.JoinRoomAsync(epoch, roomId)).Forget();
        }

        private void Ask(Confirmation confirmation) { _confirmation = confirmation; Refresh(); }
        private void Confirm()
        {
            var choice = _confirmation;
            Ask(Confirmation.None);
            if (choice != Confirmation.Leave) { return; }
            if (_game.Local != null) { _game.Menu(); }
            else { Run(Session.LeaveRoomAsync).Forget(); }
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
            _view.menu.SetActive(!online && !local);
            bool room = online && Session.RoomId != null;
            bool arena = local || (room && Session.Welcomed && Session.HasBaseline && Session.ArenaMatch &&
                (Session.Status == "Running" || Session.Status == "Finished"));
            if (!local && (!room || !Session.Welcomed)) { _confirmation = Confirmation.None; }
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
            _view.question.text = arena ? "确定退出这场球赛？" : "确定离开房间？";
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
            string problem = _error.Length > 0 ? _error : Explain(Session.LastError);
            string uplink = Session.UplinkMilliseconds is long ms ? $"上行约 {ms} ms" : "上行 --";
            _view.lobbyUplink.text = connected ? uplink : "";
            _view.lobbyDelay.SetValueWithoutNotify(Session.SimulatedLatency.UplinkMilliseconds / 10);
            _view.arenaDelay.SetValueWithoutNotify(Session.SimulatedLatency.UplinkMilliseconds / 10);
            _view.arenaDownlink.SetValueWithoutNotify(Session.SimulatedLatency.DownlinkMilliseconds / 10);
            _view.lobbyDownlink.SetValueWithoutNotify(Session.SimulatedLatency.DownlinkMilliseconds / 10);
            _view.arenaJitter.SetValueWithoutNotify(Session.SimulatedLatency.JitterMilliseconds / 10);
            _view.lobbyJitter.SetValueWithoutNotify(Session.SimulatedLatency.JitterMilliseconds / 10);
            _view.arenaJitterLabel.text = _view.lobbyJitterLabel.text = $"延迟波动 ±{Session.SimulatedLatency.JitterMilliseconds} ms";
            _view.arenaDownlinkLabel.text = _view.lobbyDownlinkLabel.text = $"模拟下行 +{Session.SimulatedLatency.DownlinkMilliseconds} ms";
            _view.arenaDelayLabel.text = _view.lobbyDelayLabel.text = $"模拟上行 +{Session.SimulatedLatency.UplinkMilliseconds} ms";
            _view.status.text = problem.Length > 0 ? problem : !connected ? (room ? "已掉线，请重连" : "连接服务器后可建房或加入") :
                !room ? "已连接，可建房或加入" : Session.Status == "WaitingForReconnect" ? "等待玩家重连" :
                $"已就绪 {Session.ReadyPlayerCount}/{Session.PlayerCount} · 2–4 人，由房主开始";
            _view.room.text = room ? RoomCode : "";
            if (arena) { RefreshArena(problem); }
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
                string name = (player.Seat + 1) + "P" + (mine == player.Seat ? " (我)" : local != null ? " (电脑)" : "");
                label.text = player.Lives > 0 ? $"{name} · {player.Lives} 生命" : $"{name} · 淘汰";
            }
            for (int i = 0; i < seats.Length; i++) { seats[i].gameObject.SetActive((visible & (1 << i)) != 0); }
            string status = winner.HasValue ? winner.Value < 0 ? "平局" : $"{winner.Value + 1}P 获胜" :
                alive <= 1 ? "等待比赛结果" : _game.CanSteer ? (local != null ? "单机球赛" : "滚动球赛") : "观战中";
            _view.arenaStatus.text = problem.Length != 0 ? problem : status;
            _view.stick.gameObject.SetActive(_game.CanSteer && alive > 1);
            int cooldown = _game.JumpCooldown;
            _view.arenaJump.interactable = _game.CanSteer && cooldown == 0 && !_game.AutomaticInput;
            _jumpLabel.text = cooldown > 0 ? $"跳跃 · {cooldown} 秒" : "跳跃";
            _view.arenaAuto.interactable = _game.CanSteer;
            _autoLabel.text = _game.AutomaticInput ? "停止随机" : "随机操作";
            if (local == null) { _arenaPredictionLabel.text = JoltWorldFactory.SupportsPrediction ?
                (Session.PredictionEnabled ? "本地预测：开" : "本地预测：关") : "服务器同步"; }
            _view.arenaPrediction.interactable = JoltWorldFactory.SupportsPrediction;
            _view.arenaLeave.interactable = local != null || (!_writing && !Session.Busy);
        }

        private static string Explain(string? code) => code switch
        {
            null => "", "PlayerLeft" => "玩家已离开，本局结束。", "ReconnectTimeout" => "重连超时，房间已关闭。",
            "HostOnly" => "只有房主可以操作。", "RoomFull" => "房间已满。",
            "RoomNotFound" or "RoomLost" => "房间已关闭或房间码有误。", "ConnectFailed" => "连接失败，请检查服务器和端口。",
            _ => code
        };
    }
}
