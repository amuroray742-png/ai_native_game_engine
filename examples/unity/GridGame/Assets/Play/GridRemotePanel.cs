#nullable enable
using System;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace AiNative.Examples.GridGame.Play
{
    // The scene owns its connection form. Each loaded client has its own room code,
    // credentials (in the session), command buttons and pointer hit region.
    public sealed class GridRemotePanel : MonoBehaviour
    {
        private GridRemoteController _game = null!;
        private string _host = "127.0.0.1";
        private string _port = "18082";
        private string _joinCode = "";
        private string _error = "";
        private bool _sending;
        private bool _details = true;
        private bool _running;
        private Vector2 _scroll;

        private void Awake() => _game = GetComponent<GridRemoteController>();

        private Rect Bounds => new Rect(8, 8, Mathf.Min(420, Screen.width - 16),
            Mathf.Min(_details ? 294 : 84, Screen.height - 16));

        internal bool BlocksPointer(Vector2 screen) => Bounds.Contains(new Vector2(screen.x, Screen.height - screen.y));

        private void OnGUI()
        {
            var session = _game.Session;
            bool running = session?.Status == "Running" && session.HasBaseline;
            if (running != _running)
            {
                _running = running;
                _details = !running && session?.Status != "Finished";
            }
            GUILayout.BeginArea(Bounds, GUI.skin.box);
            GUILayout.BeginHorizontal();
            GUILayout.Label(_game.TurnText.Length != 0 ? _game.TurnText : "GridGame multiplayer");
            if (GUILayout.Button("Connection", GUILayout.Width(94))) { _details = !_details; }
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            GUILayout.Label(_game.Counters);
            bool wasEnabled = GUI.enabled;
            GUI.enabled = _game.CanAct && !_sending;
            if (GUILayout.Button("End turn", GUILayout.Width(94))) { _game.EndTurn(); }
            GUI.enabled = wasEnabled;
            GUILayout.EndHorizontal();
            string message = _error.Length > 0 ? _error : session?.LastError ?? _game.DisplayError ?? "";
            string status = session?.Welcomed == true ? "Connected" : "Offline";
            if (session?.Seat is int seat) { status += $"   ·   Seat {(seat == 0 ? "A" : "B")}   ·   {session.Status}"; }
            if (session?.EndReason != null) { status += "   ·   " + session.EndReason; }
            GUILayout.Label(message.Length != 0 ? message : status);

            if (_details)
            {
                _scroll = GUILayout.BeginScrollView(_scroll);
                if (session == null) { GUILayout.Label("Starting network…"); }
                else { ConnectionForm(session); }
                GUILayout.EndScrollView();
            }
            GUILayout.EndArea();
        }

        private void ConnectionForm(GridRemoteSession session)
        {
            bool previous = GUI.enabled;
            GUI.enabled = previous && !_sending;
            GUILayout.BeginHorizontal();
            GUILayout.Label("Gateway", GUILayout.Width(64));
            _host = GUILayout.TextField(_host, 253);
            _port = GUILayout.TextField(_port, 5, GUILayout.Width(62));
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            if (session.Welcomed)
            {
                if (GUILayout.Button("Disconnect")) { Run(() => session.DisconnectAsync()).Forget(); }
            }
            else
            {
                GUI.enabled = GUI.enabled && !session.Busy;
                if (GUILayout.Button("Connect / resume")) { Run(() => Connect(session)).Forget(); }
            }
            GUILayout.EndHorizontal();

            GUI.enabled = previous && !_sending && session.Welcomed && !session.Busy;
            if (string.IsNullOrEmpty(session.RoomId))
            {
                if (GUILayout.Button("Create room")) { Run(() => session.CreateRoomAsync()).Forget(); }
                GUILayout.Label("Room code");
                _joinCode = GUILayout.TextField(_joinCode, 80);
                if (GUILayout.Button("Join room")) { Run(() => Join(session)).Forget(); }
            }
            else
            {
                GUILayout.Label("Room code");
                string code = session.ControlEpoch + "/" + session.RoomId;
                GUILayout.TextField(code);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Copy room code")) { GUIUtility.systemCopyBuffer = code; }
                if (GUILayout.Button("Leave room")) { Run(() => session.LeaveRoomAsync()).Forget(); }
                GUILayout.EndHorizontal();
            }
            GUI.enabled = previous;
        }

        private UniTask Connect(GridRemoteSession session)
        {
            if (!int.TryParse(_port, out int port) || port < 1 || port > 65535)
            { throw new ArgumentException("Enter a Gateway port from 1 to 65535."); }
            return session.ConnectAsync(_host.Trim(), port);
        }

        private UniTask Join(GridRemoteSession session)
        {
            string[] parts = _joinCode.Trim().Split('/');
            if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "D", out _) || !Guid.TryParseExact(parts[1], "D", out _))
            { throw new ArgumentException("Paste the room code copied by the other player."); }
            return session.JoinRoomAsync(parts[0], parts[1]);
        }

        private async UniTask Run(Func<UniTask> action)
        {
            if (_sending) { return; }
            _sending = true;
            _error = "";
            try { await action(); }
            catch (Exception error) { _error = error.Message; }
            finally { _sending = false; }
        }
    }
}
