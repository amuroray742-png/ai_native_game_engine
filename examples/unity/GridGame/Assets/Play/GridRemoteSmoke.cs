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
        private GridRemoteController _controller = null!;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Attach()
        {
            if (Argument("-remoteSmokeSeat") != null)
            {
                new GameObject("Remote Player Acceptance").AddComponent<GridRemoteSmoke>();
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
            await session.ConnectAsync("127.0.0.1", owner ? first : second);
            await Until(() => session.Welcomed, "login");
            string roomFile = Path.Combine(_output, "remote-room.txt");
            if (owner)
            {
                await session.CreateRoomAsync();
                await Until(() => session.RoomId != null, "room allocation");
                File.WriteAllText(roomFile, session.RoomId);
            }
            else
            {
                await Until(() => File.Exists(roomFile) && new FileInfo(roomFile).Length == 36, "owner room");
                await session.JoinRoomAsync(session.ControlEpoch!, File.ReadAllText(roomFile));
            }
            await Until(() => session.Status == "Running" && _controller.DisplayedTick == 0, "initial board");
            string player = session.PlayerId!;
            string match = session.RoomId!;
            long generation = session.ConnectionGeneration;
            Record("initial", 0);
            await Barrier("initial");

            for (int tick = 1; tick <= 6; tick++)
            {
                if (owner == (tick <= 3 || tick == 6))
                {
                    await Until(() => _controller.CanAct, "turn " + tick);
                    if (tick == 3 || tick == 5) { _controller.EndTurn(); }
                    else
                    {
                        int from = tick == 1 ? 0 : owner ? 1 : 2;
                        int to = tick == 1 ? 1 : owner ? 2 : 1;
                        _controller.ChooseCell(new GridPosition(from, 0));
                        _controller.ChooseCell(new GridPosition(to, 0));
                    }
                }
                await Until(() => _controller.DisplayedTick == tick, "render Tick " + tick);
                Record("tick", tick);
                await Barrier("tick-" + tick);
                if (tick != 1) { continue; }

                if (owner)
                {
                    await session.DisconnectAsync();
                    await Until(() => File.Exists(Path.Combine(_output, "guest-saw-disconnect")), "disconnect observed");
                    long start = Stopwatch.GetTimestamp();
                    await session.ConnectAsync("127.0.0.1", second);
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
            await session.LeaveRoomAsync();
            await Until(() => session.RoomId == null, "leave room");
            await session.DisconnectAsync();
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
