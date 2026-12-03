using System;
using System.Collections.Generic;
using System.Text.Json;
using AiNative.Unity.Multiplayer;
using AiNative.UnityCore.UI;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace GameRooms
{
    internal sealed class RoomPresenter : UIPresenter
    {
        private enum Mode { Menu, Local, Online }
        private readonly RoomMenu view;
        private readonly RoomApplication app;
        private readonly List<Action> unbind = new List<Action>();
        private JsonRoomSession session;
        private Mode mode;
        private bool showingRemote, writing;
        private string error;

        internal RoomPresenter(RoomMenu view, RoomApplication app)
        {
            this.view = view;
            this.app = app;
        }

        public override void Bind()
        {
            var font = Font.CreateDynamicFontFromOSFont(new[] { "PingFang SC", "Microsoft YaHei", "Noto Sans CJK SC", "Arial" }, 18);
            foreach (var label in view.GetComponentsInChildren<Text>(true)) { label.font = font; }
            unbind.Add(() => UnityEngine.Object.Destroy(font));
            Listen(view.single, () => { mode = Mode.Local; app.Game.StartLocal(); Refresh(); });
            Listen(view.online, () => { mode = Mode.Online; Refresh(); });
            Listen(view.connect, Connect);
            Listen(view.back, () => Run(Back).Forget());
            Listen(view.create, () => Run(session.CreateRoomAsync).Forget());
            Listen(view.join, Join);
            Listen(view.copy, () => GUIUtility.systemCopyBuffer = RoomCode);
            Listen(view.start, () => Run(session.StartRoomAsync).Forget());
            Listen(view.disconnect, () => Run(session.DisconnectAsync).Forget());
            Listen(view.leave, () => Run(session.LeaveRoomAsync).Forget());
            Listen(view.exitGame, () =>
            {
                if (mode == Mode.Online) { Run(session.LeaveRoomAsync).Forget(); }
                else { app.Game.StopGame(); mode = Mode.Menu; Refresh(); }
            });
        }

        private void Listen(Button button, UnityAction action)
        {
            button.onClick.AddListener(action);
            unbind.Add(() => button.onClick.RemoveListener(action));
        }

        public override void Resume()
        {
            app.Attached += Rebind;
            app.LocalEnded += Refresh;
            Rebind();
        }

        private void Rebind()
        {
            Unsubscribe();
            mode = Mode.Menu;
            writing = showingRemote = false;
            error = null;
            session = app.Session;
            if (session != null)
            {
                session.Changed += Refresh;
                session.FrameReceived += OnFrame;
            }
            Refresh();
        }

        private void Unsubscribe()
        {
            if (session == null) { return; }
            session.Changed -= Refresh;
            session.FrameReceived -= OnFrame;
            session = null;
        }

        public override void Suspend() { app.Attached -= Rebind; app.LocalEnded -= Refresh; Unsubscribe(); }
        public override void Unbind()
        {
            Suspend();
            if (view != null) { foreach (var remove in unbind) { remove(); } }
            unbind.Clear();
        }

        private string RoomCode => app.Game.Module.Id + "/" + session.ControlEpoch + "/" + session.RoomId;

        private void Connect()
        {
            string host = view.host.text.Trim();
            if (host.Length == 0 || !int.TryParse(view.port.text, out int port) || port < 1 || port > 65535)
            { error = "请填写服务器地址和有效端口。"; Refresh(); return; }
            Run(() => session.ConnectAsync(host, port)).Forget();
        }

        private void Join()
        {
            string[] parts = view.code.text.Trim().Split('/');
            if (parts.Length != 3 || parts[0] != app.Game.Module.Id)
            { error = "请粘贴这个游戏的完整房间码。"; Refresh(); return; }
            Run(() => session.JoinRoomAsync(parts[1], parts[2])).Forget();
        }

        private async UniTask Back()
        {
            await session.DisconnectAsync();
            mode = Mode.Menu;
        }

        private async UniTask Run(Func<UniTask> action)
        {
            if (writing || session == null) { return; }
            var owner = session;
            writing = true;
            error = null;
            try { await action(); }
            catch (Exception exception) { if (owner == session) { error = exception.Message; } }
            finally { if (owner == session) { writing = false; Refresh(); } }
        }

        private void OnFrame(long tick, long lastRequest, JsonElement observation)
        {
            Refresh();
            if (showingRemote) { app.ShowFrame(observation, session.Events); }
        }

        private void Refresh()
        {
            bool attached = session != null && app.Game != null;
            bool online = attached && mode == Mode.Online;
            bool room = online && session.RoomId != null;
            bool remote = room && session.Welcomed && session.HasBaseline &&
                (session.Status == "Running" || session.Status == "Finished");
            if (showingRemote != remote)
            {
                showingRemote = remote;
                if (remote) { app.Game.StartRemote(command => Run(() => app.SubmitAsync(command)).Forget()); }
                else if (attached) { app.Game.StopGame(); }
            }
            bool local = attached && mode == Mode.Local;
            view.menu.SetActive(attached && mode == Mode.Menu);
            view.lobby.SetActive(online && !remote);
            view.toolbar.SetActive(local || remote);
            if (local)
            {
                view.playStatus.text = app.Game.LocalFinished ? "本局结束" : "单机游戏";
                view.exitGame.interactable = true;
            }
            if (!online) { return; }
            bool ready = !writing && !session.Busy;
            bool connected = session.Welcomed;
            view.back.interactable = ready && !room;
            view.host.interactable = view.port.interactable = view.connect.interactable = ready && !connected;
            view.disconnect.interactable = ready && connected;
            view.code.interactable = view.join.interactable = view.create.interactable = ready && connected && !room;
            view.copy.interactable = room;
            view.start.gameObject.SetActive(room && session.HostStarts && session.HostSeat == session.Seat);
            view.start.interactable = ready && session.CanStart;
            view.leave.interactable = view.exitGame.interactable = ready && room && connected;
            view.room.text = room ? RoomCode : "";
            string problem = error ?? session.LastError;
            string waiting = !connected ? (room ? "连接断开，请重新连接" : "请连接服务器") :
                !room ? "已连接，可以建房或加入" : session.Status == "WaitingForReconnect" ? "等待玩家重连" :
                $"{session.OnlineCount}/{session.MaxPlayers} 人 · " + (session.HostStarts ? "等待房主开始" : "人齐自动开始");
            view.status.text = problem ?? waiting;
            view.playStatus.text = problem ?? (session.Status == "Finished" ? "本局结束" :
                (session.Seat == session.HostSeat ? "房主" : "玩家") + $" · 座位 {session.Seat + 1}");
            if (remote) { app.Game.EnableRemoteInput(!writing && app.CanSubmit); }
        }
    }
}
