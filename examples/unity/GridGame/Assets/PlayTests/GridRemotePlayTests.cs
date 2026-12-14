#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using AiNative.Examples.GridGame.Play;
using AiNative.GridGame;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

namespace AiNative.Examples.GridGame.PlayTests
{
    public sealed class GridRemotePlayTests
    {
        [UnityTest, Category("S6Server")]
        public IEnumerator TwoClientsFinishAcrossGateways()
        {
            string? output = Environment.GetEnvironmentVariable("AINATIVE_S6_OUTPUT");
            if (string.IsNullOrEmpty(output))
            {
                Assert.Ignore("Run scripts/server/verify_unity.py to supply two live Gateways.");
            }
            int gateway1 = Port("AINATIVE_S6_GATEWAY_1");
            int gateway2 = Port("AINATIVE_S6_GATEWAY_2");
            Assert.AreNotEqual(gateway1, gateway2);

            const string sceneName = "GridGameRemote";
            yield return SceneManager.LoadSceneAsync(sceneName, LoadSceneMode.Single);
            var a = ControllerIn(SceneManager.GetActiveScene());
            yield return SceneManager.LoadSceneAsync(sceneName, LoadSceneMode.Additive);
            var b = ControllerIn(SceneManager.GetSceneAt(SceneManager.sceneCount - 1));
            Assert.AreNotSame(a, b);
            b.BoardCamera.enabled = false;
            yield return null;
            Assert.True(a.Application.OwnsBoard(a.GetComponent<GridRemotePanel>()));
            Assert.False(b.Application.OwnsBoard(b.GetComponent<GridRemotePanel>()));
            yield return Wait(() => a.Session != null && b.Session != null, "Remote controllers did not initialize");
            var owner = a.Session!;
            var guest = b.Session!;
            Assert.AreNotSame(owner, guest);
            yield return Write(owner.ConnectAsync("127.0.0.1", gateway1));
            yield return Write(guest.ConnectAsync("127.0.0.1", gateway2));
            yield return Wait(() => owner.Welcomed && guest.Welcomed, "Two guest identities did not connect");
            yield return Write(owner.CreateRoomAsync());
            yield return Wait(() => owner.RoomId != null && owner.Seat == 0, "Missing owner seat");
            string match = owner.RoomId!;
            string epoch = owner.ControlEpoch!;
            File.WriteAllText(Path.Combine(output!, "remote-room.txt"), Guid.Parse(match).ToString("D"));
            yield return Write(guest.JoinRoomAsync(epoch, match));
            yield return Wait(() => owner.Status == "Running" && guest.Status == "Running" &&
                a.DisplayedTick == 0 && b.DisplayedTick == 0, "Both boards must render the initial snapshot");
            Assert.AreEqual(1, guest.Seat);
            // 两个场景各有完整的独立棋盘。截图只显示 A 的摄像机与面板。
            b.Display!.transform.parent.position += Vector3.right * 100;
            var frames = new List<object>();
            RecordBoth("initial", 0);

            yield return Step(1, a, () => SelectAndTarget(a, 0, 1));
            string? player = owner.PlayerId;
            long firstGeneration = owner.ConnectionGeneration;
            Assert.NotNull(player);
            Assert.AreNotEqual(player, guest.PlayerId);
            int resumedSnapshots = 0;
            var resumedEvents = new List<long?>();
            owner.Frame += (baseline, events) =>
            {
                if (baseline && owner.View != null)
                {
                    resumedSnapshots++;
                    Assert.AreEqual(0, events.Count, "A reconnect snapshot must not replay actions");
                }
                else if (!baseline) { resumedEvents.Add(owner.Tick); }
            };
            yield return Write(owner.DisconnectAsync());
            yield return Wait(() => guest.Status == "WaitingForReconnect", "The witness did not see A disconnect");
            Assert.False(owner.CanSubmit);
            Assert.False(owner.HasBaseline);
            yield return Write(owner.ConnectAsync("127.0.0.1", gateway2));
            yield return Wait(() => owner.HasBaseline && owner.Status == "Running" && guest.Status == "Running" &&
                resumedSnapshots == 1 && a.DisplayedTick == 1, "A did not render a fresh baseline on gateway 2");
            Assert.AreEqual(0, owner.Seat);
            Assert.AreEqual(match, owner.RoomId);
            Assert.AreEqual(epoch, owner.ControlEpoch);
            Assert.AreEqual(player, owner.PlayerId);
            Assert.Greater(owner.ConnectionGeneration, firstGeneration);
            Assert.AreEqual(1, owner.LastRequestSequence);
            Assert.IsEmpty(resumedEvents);
            RecordBoth("resumed", 1);
            string screenshot = Path.Combine(output!, "remote-resumed.png");
            ScreenCapture.CaptureScreenshot(screenshot);
            yield return Wait(() => File.Exists(screenshot) && new FileInfo(screenshot).Length > 100,
                "Game view screenshot was not written");

            // 重连后的第一次攻击必须通过真实设备映射、UI 归属与可交互棋盘。
            yield return Wait(() => a.CanAct, "Reconnected board is not ready");
            long firstFrame = a.Application.Controls.History!.Frame;
            var mouse = InputSystem.AddDevice<Mouse>();
            try
            {
                for (int x = 1; x <= 2; x++)
                {
                    Vector2 position = a.BoardCamera.WorldToScreenPoint(new Vector3(x, 0));
                    Assert.False(a.Application.BlocksPointer(position), "HUD covers the target cell");
                    InputSystem.QueueStateEvent(mouse, new MouseState { position = position }.WithButton(MouseButton.Left));
                    yield return null;
                    InputSystem.QueueStateEvent(mouse, new MouseState { position = position });
                    yield return null;
                }
            }
            finally { InputSystem.RemoveDevice(mouse); }
            string InputDetails()
            {
                var records = a.Application.Controls.History!.Copy().Where(e => e.Frame >= firstFrame &&
                    e.Stage is AiNative.Input.InputStage.Device or AiNative.Input.InputStage.Hit or AiNative.Input.InputStage.Cancel);
                return $"A={a.DisplayedTick} B={b.DisplayedTick} focus={Application.isFocused} " +
                    string.Join(", ", records.Take(20).Select(e => $"{e.Frame}/{e.Stage}/{e.Phase}/{e.Detail} ({e.X},{e.Y})"));
            }
            yield return Wait(() => a.DisplayedTick == 2 && b.DisplayedTick == 2,
                "Reconnected input did not reach both boards", InputDetails);
            RecordBoth("tick", 2);
            yield return Step(3, a, a.EndTurn);
            yield return Step(4, b, () => SelectAndTarget(b, 2, 1));
            yield return Step(5, b, b.EndTurn);
            yield return Step(6, a, () => SelectAndTarget(a, 1, 2));
            CollectionAssert.AreEqual(new long?[] { 2, 3, 4, 5, 6 }, resumedEvents);
            Assert.AreEqual("Finished", owner.Status);
            Assert.AreEqual("Finished", guest.Status);
            Assert.AreEqual(Side.A, owner.View!.Winner);
            Assert.AreEqual(Side.A, guest.View!.Winner);
            StringAssert.Contains("A", a.TurnText);
            a.Application.Language.Select("zh-CN");
            StringAssert.Contains("胜利", a.TurnText);
            a.Application.Language.Select("en");
            Assert.AreEqual("A wins", a.TurnText);
            a.Application.Language.Select("zh-CN");
            Assert.AreEqual(a.TurnText, b.TurnText);
            File.WriteAllText(Path.Combine(output!, "remote-frames.json"), JsonSerializer.Serialize(frames));
            // 可见客户端重连并显示最终棋盘。叠加加载的对手场景省略交互面板。
            yield return Write(owner.DisconnectAsync());
            yield return Write(owner.ConnectAsync("127.0.0.1", gateway1));
            yield return Wait(() => owner.HasBaseline && a.ShowsWinner, "Reconnect must present the finished match");
            yield return Write(guest.LeaveRoomAsync());
            yield return Wait(() => owner.RoomId == null && guest.RoomId == null, "The visible client must automatically return to the lobby");
            Assert.True(owner.Welcomed);
            Assert.AreEqual(player, owner.PlayerId);
            Assert.IsNull(a.Display);
            yield return Write(owner.DisconnectAsync());
            yield return Write(guest.DisconnectAsync());
            yield return SceneManager.UnloadSceneAsync(b.gameObject.scene);

            IEnumerator Step(long tick, GridRemoteController actor, Action act)
            {
                yield return Wait(() => actor.Session.CanSubmit, $"Seat {actor.Session.Seat} blocked before Tick {tick}");
                act();
                yield return Wait(() => a.DisplayedTick == tick && b.DisplayedTick == tick,
                    $"Both renderers must complete Tick {tick}", () => $"A {owner.Status}/{owner.Tick}/{owner.LastError}, B {guest.Status}/{guest.Tick}/{guest.LastError}");
                RecordBoth("tick", tick);
            }

            void RecordBoth(string phase, long tick)
            {
                frames.Add(Capture(a, "A", phase, tick));
                frames.Add(Capture(b, "B", phase, tick));
            }
        }

        private static void SelectAndTarget(GridRemoteController actor, int unitX, int targetX)
        {
            actor.ChooseCell(new GridPosition(unitX, 0));
            actor.ChooseCell(new GridPosition(targetX, 0));
        }

        private static object Capture(GridRemoteController controller, string client, string phase, long tick)
        {
            var session = controller.Session;
            var view = session.View!;
            Assert.NotNull(view);
            Assert.AreEqual(tick, session.Tick);
            Assert.AreEqual(tick, controller.DisplayedTick);
            var board = controller.Display!;
            Assert.NotNull(board);
            var pieces = view.Units.Select(unit =>
            {
                var child = board.transform.Find($"{unit.Side}{unit.Id}");
                Assert.NotNull(child, "Missing rendered unit " + unit.Id);
                var sprite = child.GetComponent<SpriteRenderer>();
                var pos = sprite.transform.localPosition;
                Assert.AreEqual(unit.Position.X, pos.x, .001f);
                Assert.AreEqual(unit.Position.Y, pos.y, .001f);
                Assert.AreEqual(unit.Health > 0, sprite.enabled && sprite.gameObject.activeInHierarchy);
                return new { id = unit.Id, x = pos.x, y = pos.y, visible = sprite.enabled && sprite.gameObject.activeInHierarchy };
            }).ToArray();
            var observation = new
            {
                units = view.Units.Select(unit => new { id = unit.Id, side = unit.Side.ToString(), x = unit.Position.X,
                    y = unit.Position.Y, health = unit.Health }).ToArray(),
                activeSide = view.ActiveSide.ToString(), actionPoints = view.ActionPoints,
                turnIndex = view.TurnIndex.ToString(CultureInfo.InvariantCulture), winner = view.Winner?.ToString()
            };
            return new { phase, client, tick, observation, pieces };
        }

        private static GridRemoteController ControllerIn(Scene scene) => scene.GetRootGameObjects()
            .SelectMany(root => root.GetComponentsInChildren<GridRemoteController>()).Single();

        private static int Port(string variable) =>
            int.Parse(Environment.GetEnvironmentVariable(variable) ?? throw new InvalidOperationException("Missing " + variable),
                CultureInfo.InvariantCulture);

        private static IEnumerator Write(UniTask operation)
        {
            var pending = operation.AsTask();
            yield return Wait(() => pending.IsCompleted, "Network operation timed out");
            pending.GetAwaiter().GetResult();
        }

        private static IEnumerator Wait(Func<bool> ready, string message, Func<string>? detail = null)
        {
            float deadline = Time.realtimeSinceStartup + 25;
            while (!ready())
            {
                if (Time.realtimeSinceStartup >= deadline) { Assert.Fail(message + " " + detail?.Invoke()); }
                yield return null;
            }
        }
    }
}
