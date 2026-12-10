#nullable enable
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using AiNative.Physics.Jolt;
using System;
using AiNative.Unity.Multiplayer;
using AiNative.UnityCore.UI;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.UI;
using SandboxAction = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action;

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
        private readonly SandboxRandomPush _random;
        private string? _room;
        private ulong _world;
        private Text _pauseLabel = null!;
        private Text _predictionLabel = null!;
        private Text _jumpLabel = null!, _autoLabel = null!;
        private Text _arenaPredictionLabel = null!;
        private long? _shownClientFrame, _shownServerFrame, _shownInputTarget;
        private enum Confirmation { None, Leave, Restart }
        private Confirmation _confirmation;
        private SandboxRemoteSession Session => _game.Session;

        internal SandboxFrontPresenter(SandboxFrontView view, SandboxFrontend game, SandboxApplication app)
        {
            _view = view;
            _game = game;
            _app = app;
            _random = new SandboxRandomPush(view.target, view.randomPush, view.autoPush, () => Session.Bodies,
                () => _view.play.activeInHierarchy && Session.CanPush,
                (id, impulse) => Session.PressButton(SandboxAction.PushHorizontal, id, impulse.X, impulse.Z));
        }

        public override void Bind()
        {
            _bound = true;
            _game.Stick = _view.stick;
            _view.single.gameObject.SetActive(!Application.isMobilePlatform);
            _view.stick.InputInterrupted += _game.ReleaseStick;
            _app.ApplyFont(_view);
            _pauseLabel = _view.pause.GetComponentInChildren<Text>(true);
            _predictionLabel = _view.prediction.GetComponentInChildren<Text>(true);
            _jumpLabel = _view.arenaJump.GetComponentInChildren<Text>(true);
            _autoLabel = _view.arenaAuto.GetComponentInChildren<Text>(true);
            _arenaPredictionLabel = _view.arenaPrediction.GetComponentInChildren<Text>(true);
            Listen(_view.single, _game.Single);
            Listen(_view.online, () => { _error = ""; _game.Online(); });
            Listen(_view.back, _game.Menu);
            Listen(_view.connect, Connect);
            Listen(_view.disconnect, Disconnect);
            Listen(_view.drop, Disconnect);
            Listen(_view.create, () => Run(Session.CreateRoomAsync).Forget());
            Listen(_view.join, Join);
            Listen(_view.copy, () => GUIUtility.systemCopyBuffer = RoomCode);
            Listen(_view.leaveLobby, () => Ask(Confirmation.Leave));
            Listen(_view.leave, () => Ask(Confirmation.Leave));
            Listen(_view.arenaJump, _game.Jump);
            Listen(_view.arenaAuto, () => { _game.SetAutomaticInput(!_game.AutomaticInput); Refresh(); });
            Listen(_view.arenaNetwork, () => _view.arenaNetworkPanel.SetActive(!_view.arenaNetworkPanel.activeSelf));
            Listen(_view.arenaLeave, () => Ask(Confirmation.Leave));
            Listen(_view.startMatch, () => Run(Session.StartMatchAsync).Forget());
            Listen(_view.arenaPrediction, () => { Session.SetPredictionEnabled(!Session.PredictionEnabled); Refresh(); });
            Listen(_view.sphere, () => Send(SandboxAction.SpawnSphere));
            Listen(_view.box, () => Send(SandboxAction.SpawnBox));
            Listen(_view.pushX, () => Target(SandboxAction.PushX));
            Listen(_view.pushY, () => Target(SandboxAction.PushY));
            Listen(_view.randomPush, _random.Once);
            Listen(_view.autoPush, _random.Toggle);
            Listen(_view.prediction, () => { Session.SetPredictionEnabled(!Session.PredictionEnabled); Refresh(); });
            Listen(_view.remove, () => Target(SandboxAction.Remove));
            Listen(_view.pause, () => Send(Session.Paused ? SandboxAction.Resume : SandboxAction.Pause));
            Listen(_view.restart, () => Ask(Confirmation.Restart));
            Listen(_view.confirm, Confirm);
            Listen(_view.cancel, () => Ask(Confirmation.None));
            _view.arenaDownlink.onValueChanged.AddListener(SetDownlink);
            _view.arenaDelay.onValueChanged.AddListener(SetDelay);
            _unbind.Add(() => _view.arenaDownlink.onValueChanged.RemoveListener(SetDownlink));
            _unbind.Add(() => _view.arenaDelay.onValueChanged.RemoveListener(SetDelay));
            _view.lobbyDownlink.onValueChanged.AddListener(SetDownlink);
            _view.playDownlink.onValueChanged.AddListener(SetDownlink);
            _unbind.Add(() => _view.lobbyDownlink.onValueChanged.RemoveListener(SetDownlink));
            _unbind.Add(() => _view.playDownlink.onValueChanged.RemoveListener(SetDownlink));
            _view.lobbyDelay.onValueChanged.AddListener(SetDelay);
            _view.playDelay.onValueChanged.AddListener(SetDelay);
            _unbind.Add(() => _view.lobbyDelay.onValueChanged.RemoveListener(SetDelay));
            _unbind.Add(() => _view.playDelay.onValueChanged.RemoveListener(SetDelay));
        }

        private void Listen(Button button, UnityEngine.Events.UnityAction action)
        {
            button.onClick.AddListener(action);
            _unbind.Add(() => button.onClick.RemoveListener(action));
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
            if (_view != null) { _random.Stop(); _game.SetAutomaticInput(false); }
        }

        private void UpdateMatch()
        {
            if (_view.play.activeInHierarchy) { _random.Update(); }
            else { _random.Wait(); }
            if (_view.arena.activeInHierarchy) { UpdateFrames(); }
        }

        private void UpdateFrames()
        {
            var client = _game.ClientFrame;
            var server = Session.Tick;
            var input = Session.ArenaInputTarget;
            if (client == _shownClientFrame && server == _shownServerFrame && input == _shownInputTarget) { return; }
            _shownClientFrame = client;
            _shownServerFrame = server;
            _shownInputTarget = input;
            _view.arenaFrames.text = $"客户端帧 {client}    服务端帧（已收） {server}    帧差 {SignedDelta(client - server)}\n" +
                $"输入目标帧 {input?.ToString() ?? "—"}    输入帧差 {SignedDelta(input - server)}";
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
        private void SetDownlink(float value)
        {
            Session.SimulatedDownlinkMs = Mathf.RoundToInt(value) * 10;
            Refresh();
        }
        private void SetDelay(float value)
        {
            Session.SimulatedUplinkMs = Mathf.RoundToInt(value) * 10;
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
            if (choice == Confirmation.Restart) { Send(SandboxAction.Restart); }
            if (choice == Confirmation.Leave) { Run(Session.LeaveRoomAsync).Forget(); }
        }
        private void Send(SandboxAction action) => Session.PressButton(action);
        private void Target(SandboxAction action)
        {
            if (!ulong.TryParse(_view.target.text, out ulong id) || id == 0)
            { Fail("请输入有效的物体编号。"); return; }
            Session.PressButton(action, id);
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
            _view.menu.SetActive(!online);
            bool room = online && Session.RoomId != null;
            bool live = room && Session.Welcomed && Session.HasBaseline && Session.Status == "Running";
            bool arena = room && Session.Welcomed && Session.HasBaseline && Session.ArenaMatch &&
                (live || Session.Status == "Finished");
            string? roomId = online ? Session.RoomId : null;
            ulong world = room ? Session.Generation : 0;
            if (_room != roomId || (world != 0 && _world != world))
            {
                _random.Stop();
                _view.target.text = "2";
                _room = roomId;
                _world = world;
            }
            if (!room || !Session.Welcomed) { _confirmation = Confirmation.None; }
            bool dialog = online && _confirmation != Confirmation.None;
            _view.lobby.SetActive(online && !live && !arena && !dialog);
            _view.play.SetActive(live && !arena && !dialog);
            _view.arena.SetActive(arena && !dialog);
            if (!arena || dialog || !Session.CanSteer) { _game.SetAutomaticInput(false); }
            if (!arena || dialog) { _view.arenaNetworkPanel.SetActive(false); }
            _view.dialog.SetActive(dialog);
            if (!online) { return; }
            bool ready = !Session.Busy && !_writing;
            bool connected = Session.Welcomed;
            bool act = live && Session.CanAct && !_writing;
            bool edit = act && !Session.Paused;
            _view.connect.interactable = _view.host.interactable = _view.port.interactable = ready && !connected;
            _view.disconnect.interactable = _view.drop.interactable = ready && connected;
            _view.back.interactable = ready && !room;
            _view.code.interactable = _view.create.interactable = _view.join.interactable = ready && connected && !room;
            _view.copy.interactable = room;
            bool hostWaiting = connected && room && Session.Seat == 0 && Session.Status == "WaitingForPlayers";
            _view.startMatch.gameObject.SetActive(hostWaiting);
            _view.startMatch.interactable = Session.CanStartMatch && !_writing;
            _view.join.gameObject.SetActive(!hostWaiting);
            _view.leaveLobby.interactable = _view.leave.interactable = ready && connected && room;
            _view.sphere.interactable = _view.box.interactable = _view.remove.interactable = edit;
            _view.pushX.interactable = _view.pushY.interactable = live && Session.CanPush && !Session.Paused;
            _view.pause.gameObject.SetActive(Session.Seat == 0);
            _view.restart.gameObject.SetActive(Session.Seat == 0);
            _view.pause.interactable = _view.restart.interactable = act;
            _pauseLabel.text = Session.Paused ? "继续" : "暂停";
            _predictionLabel.text = Session.PredictionEnabled ? "本地预测：开" : "本地预测：关";
            string problem = _error.Length > 0 ? _error : Explain(Session.LastError);
            string uplink = Session.UplinkMilliseconds is long ms ? $"上行约 {ms} ms" : "上行 --";
            _view.lobbyUplink.text = connected ? uplink : "";
            _view.playUplink.text = uplink;
            _view.lobbyDelay.SetValueWithoutNotify(Session.SimulatedUplinkMs / 10);
            _view.arenaDelay.SetValueWithoutNotify(Session.SimulatedUplinkMs / 10);
            _view.arenaDownlink.SetValueWithoutNotify(Session.SimulatedDownlinkMs / 10);
            _view.playDelay.SetValueWithoutNotify(Session.SimulatedUplinkMs / 10);
            _view.lobbyDownlink.SetValueWithoutNotify(Session.SimulatedDownlinkMs / 10);
            _view.playDownlink.SetValueWithoutNotify(Session.SimulatedDownlinkMs / 10);
            _view.arenaDownlinkLabel.text = _view.lobbyDownlinkLabel.text = _view.playDownlinkLabel.text = $"模拟下行 +{Session.SimulatedDownlinkMs} ms";
            _view.arenaDelayLabel.text = _view.lobbyDelayLabel.text = _view.playDelayLabel.text = $"模拟上行 +{Session.SimulatedUplinkMs} ms";
            _view.status.text = problem.Length > 0 ? problem : !connected ? (room ? "已掉线，请重连" : "连接服务器后可建房或加入") :
                !room ? "已连接，可建房或加入" : Session.Status == "WaitingForReconnect" ? "等待玩家重连" :
                $"已就绪 {Session.ReadyPlayerCount}/{Session.PlayerCount} · 2–4 人，由房主开始";
            _view.room.text = room ? RoomCode : "";
            _view.counters.text = $"{(Session.Seat == 0 ? "房主" : "玩家")} · {(Session.Paused ? "已暂停" : "运行中")} · 步数 {Session.Tick}";
            _view.feedback.text = problem.Length > 0 ? problem : $"物体数量 {Session.Bodies.Count}";
            _view.question.text = _confirmation == Confirmation.Restart ? "重开会清除双方摆好的物体，确定重开？" :
                arena ? "确定退出这场球赛？" : "确定离开房间？";
            if (arena) { RefreshArena(problem); }
        }

        private void RefreshArena(string problem)
        {
            UpdateFrames();
            var world = Session.MotionFrame!;
            var seats = _view.lives;
            int visible = 0;
            int alive = 0;
            foreach (var player in world.Players)
            {
                if (player.Lives > 0) { alive++; }
                var label = seats[player.Seat];
                visible |= 1 << player.Seat;
                label.color = SandboxDisplay.PlayerColor(player.Seat);
                string name = (player.Seat + 1) + "P" + (Session.Seat == player.Seat ? " (我)" : "");
                label.text = player.Lives > 0 ? $"{name} · {player.Lives} 生命" : $"{name} · 淘汰";
            }
            for (int i = 0; i < seats.Length; i++) { seats[i].gameObject.SetActive((visible & (1 << i)) != 0); }
            string status = world.HasWinnerSeat ? world.WinnerSeat < 0 ? "平局" : $"{world.WinnerSeat + 1}P 获胜" :
                alive <= 1 ? "等待比赛结果" : Session.CanSteer ? "滚动球赛" : "观战中";
            _view.arenaStatus.text = problem.Length != 0 ? problem : status;
            _view.stick.gameObject.SetActive(Session.CanSteer && alive > 1);
            int cooldown = Session.JumpCooldownSeconds;
            _view.arenaJump.interactable = Session.CanSteer && cooldown == 0 && !_game.AutomaticInput;
            _jumpLabel.text = cooldown > 0 ? $"跳跃 · {cooldown} 秒" : "跳跃";
            _view.arenaAuto.interactable = Session.CanSteer;
            _autoLabel.text = _game.AutomaticInput ? "停止随机" : "随机操作";
            _arenaPredictionLabel.text = JoltWorldFactory.SupportsPrediction ? _predictionLabel.text : "服务器同步";
            _view.arenaPrediction.interactable = JoltWorldFactory.SupportsPrediction;
            _view.arenaLeave.interactable = !_writing && !Session.Busy;
        }

        private static string Explain(string? code) => code switch
        {
            null => "", "PlayerLeft" => "玩家已离开，本局结束。", "ReconnectTimeout" => "重连超时，房间已关闭。",
            "HostOnly" => "只有房主可以操作。", "UnknownBody" => "找不到这个物体。", "StaticBody" => "场地固定，不能推动或删除。",
            "StaleWorld" => "世界已重开，请重新操作。", "WorldPaused" => "世界已暂停。", "RoomFull" => "房间已满。",
            "RoomNotFound" or "RoomLost" => "房间已关闭或房间码有误。", "ConnectFailed" => "连接失败，请检查服务器和端口。",
            _ => code
        };
    }
}
