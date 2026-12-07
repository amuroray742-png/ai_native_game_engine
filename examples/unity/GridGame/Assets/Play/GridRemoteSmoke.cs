#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using AiNative.GridGame;
using AiNative.Hosting;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace AiNative.Examples.GridGame.Play
{
    /// <summary>Drives one real client process in the remote scene when the acceptance runner supplies a seat.</summary>
    public sealed class GridRemoteSmoke : MonoBehaviour
    {
        private string _seat = "";
        private string _peer = "";
        private string _output = "";
        private readonly List<JsonElement> _frames = new();
        private GridRemoteView _panel = null!;
        private GridRemoteController _controller = null!;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Attach()
        {
            if (Argument("-remoteSmokeSeat") != null)
            {
                var root = new GameObject("Remote Player Acceptance");
                DontDestroyOnLoad(root);
                root.AddComponent<GridRemoteSmoke>();
            }
        }

        private static string? Argument(string name)
        {
            string[] args = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(args, name);
            return index < 0 || index + 1 >= args.Length ? null : args[index + 1];
        }

        private async UniTaskVoid Start()
        {
            int exit = 1;
            try
            {
                _seat = Argument("-remoteSmokeSeat")!;
                if (_seat != "A" && _seat != "B") { throw new ArgumentException("Invalid validation seat"); }
                _peer = _seat == "A" ? "B" : "A";
                _output = Argument("-remoteSmokeOutput")!;
                var menu = await GridSmokeInput.Window<GridMenu>();
                await GridSmokeInput.PressAsync(menu.online);
                _panel = await GridSmokeInput.Window<GridRemoteView>();
                _controller = FindFirstObjectByType<GridRemoteController>();
                int first = int.Parse(Argument("-remoteGateway1")!, CultureInfo.InvariantCulture);
                int second = int.Parse(Argument("-remoteGateway2")!, CultureInfo.InvariantCulture);
                await Duel(first, second);
                exit = 0;
            }
            catch (Exception error)
            {
                UnityEngine.Debug.LogException(error);
                if (!string.IsNullOrEmpty(_output)) { File.WriteAllText(Path.Combine(_output, _seat + ".error"), error.ToString()); }
            }
#if UNITY_EDITOR
            UnityEditor.EditorApplication.Exit(exit);
#else
            Application.Quit(exit);
#endif
        }

        private async UniTask Duel(int first, int second)
        {
            await Until(() => _controller.Session != null, "scene initialization");
            GridRemoteSession session = _controller.Session;
            bool owner = _seat == "A";
            _panel.port.text = (owner ? first : second).ToString(CultureInfo.InvariantCulture);
            await GridSmokeInput.PressAsync(_panel.connect);
            await Until(() => session.Welcomed, "login");
            string roomFile = Path.Combine(_output, "remote-room.txt");
            if (owner)
            {
                await GridSmokeInput.PressAsync(_panel.create);
                await Until(() => session.RoomId != null, "room allocation");
                await GridSmokeInput.PressAsync(_panel.copy);
                await GridSmokeInput.Screenshot(Path.Combine(_output, "lobby.png"));
                string code = GUIUtility.systemCopyBuffer;
                if (code != session.ControlEpoch + "/" + session.RoomId) { throw new InvalidDataException("Clipboard room code differs."); }
                File.WriteAllText(roomFile, session.RoomId);
                PublishInvite(Path.Combine(_output, "invite.txt"), code);
            }
            else
            {
                string invite = Path.Combine(_output, "invite.txt");
                await Until(() => File.Exists(invite) && new FileInfo(invite).Length == 73, "copied invitation");
                _panel.code.text = File.ReadAllText(invite);
                await GridSmokeInput.PressAsync(_panel.join);
            }
            await Until(() => session.Status == "Running" && _controller.DisplayedTick == 0, "initial board");
            string player = session.PlayerId!;
            string match = session.RoomId!;
            long generation = session.ConnectionGeneration;
            Record("initial", 0);
            await Barrier("initial");

            for (int tick = 1; tick <= 6; tick++)
            {
                if (tick == 6)
                {
                    if (!owner)
                    {
                        await GridSmokeInput.PressAsync(_panel.back);
                        if (!_panel.confirmation.activeInHierarchy) { throw new InvalidDataException("Leave confirmation did not open."); }
                    }
                    await Barrier("before-final-attack");
                }
                if (owner == (tick <= 3 || tick == 6))
                {
                    await Until(() => _controller.CanAct, "turn " + tick);
                    if (tick == 3 || tick == 5) { await GridSmokeInput.PressAsync(_panel.endTurn); }
                    else
                    {
                        int from = tick == 1 ? 0 : owner ? 1 : 2;
                        int to = tick == 1 ? 1 : owner ? 2 : 1;
                        _controller.HandlePointer(_controller.BoardCamera.WorldToScreenPoint(new Vector3(from, 0, 0)));
                        _controller.HandlePointer(_controller.BoardCamera.WorldToScreenPoint(new Vector3(to, 0, 0)));
                    }
                }
                await Until(() => _controller.DisplayedTick == tick, "render Tick " + tick);
                Record("tick", tick);
                if (tick < 6) { await Barrier("tick-" + tick); }
                if (tick != 1) { continue; }

                if (owner)
                {
                    await GridSmokeInput.PressAsync(_panel.back);
                    await GridSmokeInput.PressAsync(_panel.cancel);
                    if (_panel.confirmation.activeSelf || session.RoomId != match) { throw new InvalidDataException("Cancel left the room."); }
                    await GridSmokeInput.PressAsync(_panel.details);
                    await GridSmokeInput.PressAsync(_panel.disconnect);
                    await Until(() => File.Exists(Path.Combine(_output, "guest-saw-disconnect")), "disconnect observed");
                    long start = Stopwatch.GetTimestamp();
                    _panel.port.text = second.ToString(CultureInfo.InvariantCulture);
                    await GridSmokeInput.PressAsync(_panel.connect);
                    await Until(() => session.HasBaseline && session.CanSubmit && _controller.DisplayedTick == 1, "reconnected baseline");
                    if (session.PlayerId != player || session.RoomId != match || session.Seat != 0 ||
                        session.LastRequestSequence != 1 || session.ConnectionGeneration <= generation)
                    { throw new InvalidDataException("Reconnected identity or high-water mark differs"); }
                    double elapsed = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
                    File.WriteAllText(Path.Combine(_output, "reconnect-ms.txt"), elapsed.ToString("R", CultureInfo.InvariantCulture));
                    string screenshot = Path.Combine(_output, "remote-resumed.png");
                    ScreenCapture.CaptureScreenshot(screenshot);
                    await Until(() => File.Exists(screenshot) && new FileInfo(screenshot).Length > 100, "reconnect screenshot");
                }
                else
                {
                    await Until(() => session.Status == "WaitingForReconnect", "waiting for owner");
                    File.WriteAllText(Path.Combine(_output, "guest-saw-disconnect"), "");
                    await Until(() => session.Status == "Running" && _controller.DisplayedTick == 1, "owner returned");
                }
                Record("resumed", 1);
                await Barrier("resumed");
            }

            if (session.View!.Winner != Side.A || session.Status != "Finished" || _frames.Count != 8)
            { throw new InvalidDataException("Remote duel did not reach the expected terminal state"); }
            File.WriteAllBytes(Path.Combine(_output, _seat + "-frames.json"), JsonData.Bytes(writer =>
            {
                writer.WriteStartArray();
                foreach (JsonElement frame in _frames) { frame.WriteTo(writer); }
                writer.WriteEndArray();
            }));
            if (!_panel.turn.gameObject.activeInHierarchy || _panel.confirmation.activeSelf || _panel.turn.text != "A 方胜利") { throw new InvalidDataException("The final board did not show the winner."); }
            float resultShown = Time.realtimeSinceStartup;
            await Until(() => session.RoomId == null && _controller.Display == null && _panel.form.activeInHierarchy &&
                _panel.create.IsInteractable() && _panel.join.IsInteractable(), "automatic return to the connected lobby");
            if (Time.realtimeSinceStartup - resultShown < GridUiApplication.ResultDisplaySeconds - 0.2f ||
                session.PlayerId != player || !session.Welcomed)
            { throw new InvalidDataException("The result closed too soon or the lobby lost its player."); }
            await Barrier("finished-room-left");
            // A second room verifies that a confirmed exit terminates a running game for the peer.
            string next = Path.Combine(_output, "second-invite.txt");
            if (owner)
            {
                await GridSmokeInput.PressAsync(_panel.create);
                await Until(() => session.RoomId != null, "second room");
                await GridSmokeInput.PressAsync(_panel.copy);
                PublishInvite(next, GUIUtility.systemCopyBuffer);
            }
            else
            {
                await Until(() => File.Exists(next) && new FileInfo(next).Length == 73, "second invitation");
                _panel.code.text = File.ReadAllText(next);
                await GridSmokeInput.PressAsync(_panel.join);
            }
            await Until(() => session.Status == "Running", "second match");
            await Barrier("second-running");
            if (owner)
            {
                await GridSmokeInput.PressAsync(_panel.back);
                await GridSmokeInput.PressAsync(_panel.confirm);
                await GridSmokeInput.Window<GridMenu>();
            }
            else
            {
                await Until(() => session.EndReason == "PlayerLeft" || session.RoomId == null, "peer left the match");
            }
        }

        private static void PublishInvite(string path, string code)
        {
            File.WriteAllText(path + ".tmp", code);
            File.Move(path + ".tmp", path);
        }

        private async UniTask Barrier(string phase)
        {
            File.WriteAllText(Path.Combine(_output, phase + "-" + _seat), "");
            await Until(() => File.Exists(Path.Combine(_output, phase + "-" + _peer)), phase);
        }

        private async UniTask Until(Func<bool> ready, string step)
        {
            float deadline = Time.realtimeSinceStartup + 45;
            while (!ready())
            {
                if (Time.realtimeSinceStartup > deadline)
                { throw new TimeoutException(step + ": " + _controller?.Session?.LastError + " " + _controller?.DisplayError); }
                await UniTask.NextFrame();
            }
        }

        private void Record(string phase, int tick)
        {
            var view = _controller.Session.View!;
            var display = _controller.Display!;
            _frames.Add(JsonData.Write(w =>
            {
                w.WriteStartObject();
                w.WriteString("client", _seat); w.WriteString("phase", phase); w.WriteNumber("tick", tick);
                w.WriteStartObject("observation");
                w.WriteString("activeSide", view.ActiveSide.ToString());
                w.WriteNumber("actionPoints", view.ActionPoints);
                w.WriteString("turnIndex", view.TurnIndex.ToString(CultureInfo.InvariantCulture));
                w.WriteString("winner", view.Winner?.ToString());
                w.WriteStartArray("units");
                foreach (var unit in view.Units)
                {
                    w.WriteStartObject();
                    w.WriteNumber("id", unit.Id); w.WriteString("side", unit.Side.ToString());
                    w.WriteNumber("x", unit.Position.X); w.WriteNumber("y", unit.Position.Y); w.WriteNumber("health", unit.Health);
                    w.WriteEndObject();
                }
                w.WriteEndArray(); w.WriteEndObject();
                w.WriteStartArray("pieces");
                foreach (var unit in view.Units)
                {
                    var sprite = display.transform.Find($"{unit.Side}{unit.Id}").GetComponent<SpriteRenderer>();
                    Vector3 position = sprite.transform.localPosition;
                    w.WriteStartObject();
                    w.WriteNumber("id", unit.Id); w.WriteNumber("x", position.x); w.WriteNumber("y", position.y);
                    w.WriteBoolean("visible", sprite.enabled && sprite.gameObject.activeInHierarchy);
                    w.WriteEndObject();
                }
                w.WriteEndArray(); w.WriteEndObject();
            }));
        }
    }
}
