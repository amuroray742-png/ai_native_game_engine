#if UNITY_EDITOR || AINATIVE_ACCEPTANCE
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AiNative.Hosting;
using AiNative.Unity.Multiplayer.Acceptance;
using Cysharp.Threading.Tasks;
using Google.Protobuf;
using UnityEngine;
using UnityEngine.EventSystems;

namespace AiNative.Examples.PhysicsPlay
{
    internal sealed class ArenaClientSmoke : MonoBehaviour
    {
        private int _client, _participants = 4;
        private string _output = "";
        private readonly List<string> _frames = new List<string>();
        private SandboxRemoteSession _session = null!;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void StartDriver()
        {
            string? number = ArenaPlayerSmoke.Argument("-arenaClient");
            if (number == null) { return; }
            new GameObject("Arena acceptance").AddComponent<ArenaClientSmoke>().Run(int.Parse(number)).Forget(Debug.LogException);
        }

        private static UniTask Until(Func<bool> predicate, string stage) =>
            TwoClientRun.WaitUntilAsync(predicate, stage, 60);
        private string FileFor(string stage) => Path.Combine(_output, stage);
        private void Publish(string name, string value)
        {
            File.WriteAllText(FileFor(name + ".tmp"), value);
            File.Move(FileFor(name + ".tmp"), FileFor(name));
        }

        private async UniTask Barrier(string name)
        {
            Publish(name + _client, "ok");
            await Until(() => Enumerable.Range(0, _participants).All(i => File.Exists(FileFor(name + i))), name);
        }

        private void Record()
        {
            var world = _session.MotionFrame;
            if (world == null || world.Players.Count != 4 || _session.Tick < 300 || _session.Tick > 420) { return; }
            int neutral = _session.Bodies.Count(b => b.Dynamic) - world.Players.Count(p => p.Lives > 0);
            _frames.Add(_session.Tick + " " + neutral + " " + JsonData.Hash(world.ToByteArray()));
        }

        private async UniTask Run(int client)
        {
            _client = client;
            string? contactScenario = ArenaPlayerSmoke.Argument("-arenaContact");
            if (contactScenario != null) { _participants = 2; }
            _output = ArenaPlayerSmoke.Argument("-sandboxOutput")!;
            try
            {
                await Until(() => FindFirstObjectByType<SandboxFrontView>() != null, "menu");
                double menu = Time.realtimeSinceStartupAsDouble;
                long menuBytes = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong();
                var view = FindFirstObjectByType<SandboxFrontView>();
                var game = FindFirstObjectByType<SandboxFrontend>();
                FindFirstObjectByType<SandboxApplication>().Language.Select("zh-CN");
                await ArenaSmokeUi.Click(view.online);
                _session = game.Session;
                if (contactScenario != null)
                {
                    _session.SimulatedLatency.UplinkMilliseconds = int.Parse(ArenaPlayerSmoke.Argument("-arenaUplinkMs") ?? "0");
                    _session.SimulatedLatency.DownlinkMilliseconds = int.Parse(ArenaPlayerSmoke.Argument("-arenaDownlinkMs") ?? "0");
                }
                view.port.text = ArenaPlayerSmoke.Argument("-arenaPort")!;
                double connect = Time.realtimeSinceStartupAsDouble;
                await ArenaSmokeUi.Click(view.connect);
                await Until(() => _session.Welcomed && !_session.Busy, "connected");
                double welcome = Time.realtimeSinceStartupAsDouble;
                if (client == 0)
                {
                    await ArenaSmokeUi.Click(view.create);
                    await Until(() => _session.RoomId != null && !_session.Busy, "room created");
                    await ArenaSmokeUi.Click(view.copy);
                    Publish("invitation", GUIUtility.systemCopyBuffer);
                }
                else
                {
                    await Until(() => File.Exists(FileFor("invitation")), "invitation");
                    view.code.text = File.ReadAllText(FileFor("invitation"));
                    await ArenaSmokeUi.Click(view.join);
                }
                await Until(() => _session.HasBaseline && _session.RoomId != null && !_session.Busy, "joined");
                _session.Frame += Record;
                double joined = Time.realtimeSinceStartupAsDouble;
                await Barrier("joined");
                if (client == 0) { await ArenaSmokeUi.Click(view.startMatch); }
                await Until(() => _session.CanSteer && _session.MotionFrame?.Players.Count == _participants && view.stick.isActiveAndEnabled, "arena players");
                if (contactScenario != null)
                {
                    await ArenaContactSmoke.Run(game, view.stick, contactScenario, _output);
                    await Barrier("recorded");
                    Publish("passed" + client, _session.Seat!.Value.ToString());
                    Application.Quit(0);
                    return;
                }
                int seat = _session.Seat!.Value;
                ulong ball = _session.MotionFrame!.Players.Single(p => p.Seat == seat).BodyId;
                bool measured = ArenaPlayerSmoke.Argument("-arenaBenchmark") == "yes";
                if (measured)
                {
                    double playable = Time.realtimeSinceStartupAsDouble;
                    Publish($"startup-{seat}.csv", "menuMs,lobbyMs,connectMs,roomMs,syncToControlMs,menuAllocatedBytes\n" +
                        FormattableString.Invariant($"{menu * 1000:R},{(connect - menu) * 1000:R},{(welcome - connect) * 1000:R},{(joined - welcome) * 1000:R},{(playable - joined) * 1000:R},{menuBytes}"));
                    using var benchmark = new ArenaPredictionBenchmark(game, ball, seat, _output);
                    await TwoClientRun.WaitUntilAsync(() => benchmark.Complete, "prediction benchmark", 210);
                    benchmark.Save();
                    await Barrier("measured");
                }
                var rect = (RectTransform)view.stick.transform;
                var point = RectTransformUtility.WorldToScreenPoint(null, rect.TransformPoint(rect.rect.center + Vector2.right * 27));
                var input = new PointerEventData(EventSystem.current) { position = point, pointerId = 1 };
                ExecuteEvents.Execute(view.stick.gameObject, input, ExecuteEvents.pointerDownHandler);
                await Until(() => _session.MotionFrame!.Players.Single(p => p.Seat == seat).StickX > 0, "applied stick");
                ExecuteEvents.Execute(view.stick.gameObject, input, ExecuteEvents.pointerUpHandler);
                await Until(() => _session.MotionFrame!.Players.Single(p => p.Seat == seat).StickX == 0, "released");
                if (client == 1)
                {
                    await ArenaSmokeUi.Click(view.arenaNetwork);
                    view.arenaDelay.value = 6;
                    view.arenaDownlink.value = 8;
                    view.arenaJitter.value = 2;
                    if (_session.SimulatedLatency.UplinkMilliseconds != 60 || _session.SimulatedLatency.DownlinkMilliseconds != 80 ||
                        _session.SimulatedLatency.JitterMilliseconds != 20 || view.lobbyJitter.value != 2)
                    { throw new InvalidDataException("In-match delay sliders did not update the transport."); }
                    await ArenaSmokeUi.Click(view.arenaNetwork);
                    // 压测结束时已有 60 个中立物，碰撞会限制跳跃高度。核对权威冷却和可见上升。
                    long previousJump = _session.NextJumpTick;
                    float startY = _session.Bodies.Single(b => b.Id == ball).Position.Y;
                    float requiredY = measured ? startY + .01f : 1f;
                    await ArenaSmokeUi.Click(view.arenaJump);
                    await Until(() => _session.NextJumpTick > previousJump && _session.JumpCooldownSeconds > 0 &&
                        _session.Bodies.Any(b => b.Id == ball && b.Position.Y > requiredY), "network jump");
                    await ArenaSmokeUi.Click(view.arenaAuto);
                    await Until(() => _session.MotionFrame!.Players.Any(p => p.Seat == seat &&
                        (p.StickX != 0 || p.StickZ != 0)), "random movement");
                    await ArenaSmokeUi.Click(view.arenaAuto);
                    await Until(() => _session.MotionFrame!.Players.Any(p => p.Seat == seat &&
                        p.StickX == 0 && p.StickZ == 0), "stop random movement");
                    await Until(() => _session.RoundTripMilliseconds >= 100 &&
                        view.arenaFrames.text.EndsWith($"我的往返延迟 {_session.RoundTripMilliseconds:F0} ms", StringComparison.Ordinal),
                        "scoreboard RTT with simulated uplink, downlink and jitter");
                    Debug.Log($"Arena latency check: uplink 60 ms, downlink 80 ms, jitter ±20 ms, RTT {_session.RoundTripMilliseconds:F0} ms");
                }
                await Barrier("released");
                if (client == 3)
                {
                    long tick = _session.Tick!.Value;
                    await _session.DisconnectAsync();
                    Publish("disconnected", tick.ToString());
                    await Until(() => File.Exists(FileFor("continued")), "other clients continued");
                    await _session.ConnectAsync("127.0.0.1", int.Parse(view.port.text));
                    await Until(() => _session.CanSteer && _session.MotionFrame?.Players.Count == 4, "reconnected");
                    if (_session.Seat != seat || _session.MotionFrame!.Players.Single(p => p.Seat == seat).BodyId != ball)
                    { throw new InvalidDataException("Reconnect changed player ownership."); }
                }
                else if (client == 0)
                {
                    await Until(() => File.Exists(FileFor("disconnected")), "peer disconnected");
                    long tick = long.Parse(File.ReadAllText(FileFor("disconnected")));
                    await Until(() => _session.Tick >= tick + 15, "physics advanced without peer");
                    Publish("continued", "ok");
                }
                await Until(() => _session.Tick >= 423, "first neutral drop");
                long before = _session.Tick!.Value;
                await Until(() => game.ClientFrame > before && _session.Tick > before &&
                    view.arenaFrames.isActiveAndEnabled &&
                    _session.ArenaInputTarget is long target && target > _session.Tick &&
                    _session.RoundTripMilliseconds.HasValue &&
                    view.arenaFrames.text == $"客户端帧 {game.ClientFrame}    服务端帧（已收） {_session.Tick}    帧差 " +
                        (game.ClientFrame > _session.Tick ? "+" : "") + (game.ClientFrame - _session.Tick) +
                        $"\n输入目标帧 {target}    输入帧差 +{target - _session.Tick}    我的往返延迟 {_session.RoundTripMilliseconds:F0} ms",
                    "live frame counters after idle or reconnect");
                File.WriteAllLines(FileFor("frames-" + client + ".txt"), _frames.ToArray());
                if (client == 0 && !Application.isBatchMode)
                {
                    ScreenCapture.CaptureScreenshot(FileFor("arena.png"));
                    await Until(() => File.Exists(FileFor("arena.png")) && new FileInfo(FileFor("arena.png")).Length > 100, "arena screenshot");
                }
                await Barrier("observed");
                if (client != 0)
                {
                    await _session.LeaveRoomAsync();
                    await Until(() => _session.RoomId == null, "left");
                }
                else
                {
                    await Until(() => _session.Status == "Finished" && _session.MotionFrame?.HasWinnerSeat == true, "winner confirmed");
                    if (_session.MotionFrame!.WinnerSeat != seat) { throw new InvalidDataException("Wrong winner."); }
                    if (game.ClientFrame != _session.Tick ||
                        view.arenaFrames.text != $"客户端帧 {_session.Tick}    服务端帧（已收） {_session.Tick}    帧差 0\n输入目标帧 —    输入帧差 —    我的往返延迟 {_session.RoundTripMilliseconds:F0} ms")
                    { throw new InvalidDataException("The scoreboard did not stop at the deciding frame."); }
                }
                Publish("passed" + client, seat.ToString());
                Application.Quit(0);
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                File.WriteAllText(FileFor("failure-" + client + ".txt"), error.ToString());
                Application.Quit(1);
            }
        }
    }
}
#endif
