#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AiNative.Hosting;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Rendering;
using UnityEngine.UI;
using SandboxAction = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action;

namespace AiNative.Examples.PhysicsPlay
{
    // Only opt-in command-line acceptance clients start the driver.
    internal sealed class SandboxClientSmoke : MonoBehaviour
    {
        private string _seat = "", _output = "";
        private SandboxFrontView _view = null!;
        private SandboxFrontend _game = null!;
        private SandboxRemoteSession Session => _game.Session;
        private bool Owner => _seat == "A";

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void StartDriver()
        {
            if (PhysicsPlayerSmoke.Argument("-playerSmokeResult") == null && PhysicsPlayerSmoke.Argument("-sandboxSeat") == null)
            { return; }
            new GameObject("Sandbox acceptance").AddComponent<SandboxClientSmoke>().RunAsync().Forget(Debug.LogException);
        }

        private async UniTask RunAsync()
        {
            try
            {
                await Until(() => FindFirstObjectByType<SandboxFrontView>() != null, "main menu");
                _view = FindFirstObjectByType<SandboxFrontView>();
                _game = FindFirstObjectByType<SandboxFrontend>();
                if (PhysicsPlayerSmoke.Argument("-playerSmokeResult") != null)
                {
                    string directory = Path.GetDirectoryName(PhysicsPlayerSmoke.Argument("-playerSmokeResult"))!;
                    await Capture(Path.Combine(directory, "menu.png"));
                    await Click(_view.single);
                    return;
                }
                _output = PhysicsPlayerSmoke.Argument("-sandboxOutput")!;
                _seat = PhysicsPlayerSmoke.Argument("-sandboxSeat")!;
                string first = PhysicsPlayerSmoke.Argument("-sandboxPort1")!;
                string second = PhysicsPlayerSmoke.Argument("-sandboxPort2")!;
                await Click(_view.online);
                _view.port.text = Owner ? first : second;
                await Click(_view.connect);
                await Until(() => Session.Welcomed && !Session.Busy, "gateway welcome");
                await Room("first", Owner);
                string original = Session.RoomId!;
                if (Owner) { await Click(_view.sphere); }
                await Until(() => Session.Bodies.Any(b => b.Id == 3), "shared sphere");
                await Barrier("spawn");
                if (!Owner)
                {
                    _view.target.text = "3";
                    await Click(_view.pushX);
                    await Until(() => !Session.Busy && Session.LastError == null, "confirmed push");
                }
                await Barrier("push");
                await Until(() => Session.Bodies.Single(b => b.Id == 3).Position.X > -1.99f, "physical motion");
                if (Owner) { await Click(_view.pause); }
                await Until(() => Session.Paused && !Session.Busy, "paused world");
                Record("paused");
                if (Owner) { await Capture(Path.Combine(_output, "shared-world.png")); }
                await Barrier("paused");
                if (!Owner)
                {
                    if (_view.restart.gameObject.activeInHierarchy || _view.sphere.IsInteractable())
                    { throw new InvalidDataException("Guest or paused controls available."); }
                    await Session.SubmitAsync(SandboxAction.Restart);
                    await Until(() => !Session.Busy && Session.LastError == "HostOnly", "guest restart rejected");
                }
                await Barrier("denied");
                await Reconnect("paused-recovery", second, true);
                if (Owner) { await Click(_view.pause); }
                await Until(() => !Session.Paused && Session.CanAct, "resumed");
                if (!Owner)
                {
                    _view.target.text = "3";
                    await Click(_view.remove);
                }
                await Until(() => Session.Bodies.Count == 2, "shared deletion");
                await Barrier("deleted");
                await Reconnect("running-recovery", first, false);
                if (Owner)
                {
                    await Click(_view.restart);
                    await Click(_view.cancel);
                    if (Session.Generation != 1) { throw new InvalidDataException("Cancelled restart applied."); }
                    await Click(_view.restart);
                    await Click(_view.confirm);
                }
                await Until(() => Session.Generation == 2 && Session.Bodies.Count == 2, "fresh world");
                await Barrier("restarted");
                if (Owner) { await Click(_view.leave); await Click(_view.confirm); }
                await Until(() => Session.RoomId == null && Session.Welcomed && !Session.Busy, "return to lobby");
                await Barrier("lobby");
                await Room("second", !Owner);
                if (Session.RoomId == original || Session.Generation != 1 || Session.Bodies.Count != 2)
                { throw new InvalidDataException("Second room retained the first world."); }
                await Barrier("second-ready");
                if (!Owner) { await Click(_view.leave); await Click(_view.confirm); }
                await Until(() => Session.RoomId == null && Session.Welcomed && !Session.Busy, "second lobby");
                Signal("passed");
                Application.Quit(0);
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                if (_output.Length > 0) { File.WriteAllText(Path.Combine(_output, _seat + "-failure.txt"), error.ToString()); }
                Application.Quit(1);
            }
        }

        private async UniTask Room(string name, bool create)
        {
            string path = Path.Combine(_output, name + "-invite");
            if (create)
            {
                await Click(_view.create);
                await Until(() => Session.RoomId != null && !Session.Busy, "created " + name);
                await Click(_view.copy);
                File.WriteAllText(path, GUIUtility.systemCopyBuffer);
            }
            else
            {
                await Until(() => File.Exists(path) && new FileInfo(path).Length == 89, "invitation " + name);
                _view.code.text = File.ReadAllText(path);
                await Click(_view.join);
            }
            await Until(() => Session.CanAct && Session.Bodies.Count >= 2, "both players " + name);
        }

        private async UniTask Reconnect(string stage, string port, bool paused)
        {
            long generation = Session.ConnectionGeneration;
            if (Owner)
            {
                await Click(_view.drop);
                await Until(() => File.Exists(Marker(stage + "-frozen", "B")), "peer observed disconnect");
                _view.port.text = port;
                await Click(_view.connect);
            }
            else
            {
                await Until(() => Session.Status == "WaitingForReconnect", "frozen room");
                long? tick = Session.Tick;
                await UniTask.Delay(250, ignoreTimeScale: true);
                if (Session.Tick != tick) { throw new InvalidDataException("World advanced during reconnect."); }
                Signal(stage + "-frozen");
            }
            await Until(() => Session.CanAct && Session.Paused == paused && (!Owner || Session.ConnectionGeneration > generation), stage);
            if (paused) { Record("restored"); }
            await Barrier(stage);
        }

        private void Record(string stage)
        {
            foreach (var body in Session.Bodies)
            {
                var item = GameObject.Find("Body " + body.Id);
                if (item == null || Vector3.Distance(item.transform.position, SandboxDisplay.Vector(body.Position)) > .0001f ||
                    Quaternion.Angle(item.transform.rotation, SandboxDisplay.Rotation(body.Rotation)) > .1f)
                { throw new InvalidDataException("Displayed pose differs for body " + body.Id); }
            }
            var bytes = SandboxWire.EncodeWorld(Session.Bodies, Session.Generation, Session.Paused);
            File.WriteAllText(Marker(stage + "-world", _seat), Session.Tick + "/" + JsonData.Hash(bytes.ToByteArray()));
        }
        private string Marker(string stage, string seat) => Path.Combine(_output, stage + "-" + seat);
        private void Signal(string stage) => File.WriteAllText(Marker(stage, _seat), "ok");
        private async UniTask Barrier(string stage)
        {
            Signal(stage);
            await Until(() => File.Exists(Marker(stage, Owner ? "B" : "A")), stage);
        }

        private static async UniTask Capture(string path)
        {
            await Until(() => SplashScreen.isFinished, "splash screen");
            await UniTask.NextFrame(PlayerLoopTiming.LastPostLateUpdate);
            ScreenCapture.CaptureScreenshot(path);
            await Until(() => File.Exists(path) && new FileInfo(path).Length > 100, "screenshot");
        }

        internal static async UniTask Click(Button button)
        {
            var hits = new List<RaycastResult>();
            var rect = (RectTransform)button.transform;
            await Until(() =>
            {
                Canvas.ForceUpdateCanvases();
                var system = EventSystem.current;
                var pointer = new PointerEventData(system) { position = RectTransformUtility.WorldToScreenPoint(null, rect.TransformPoint(rect.rect.center)) };
                hits.Clear();
                system.RaycastAll(pointer, hits);
                if (!button.IsInteractable() || hits.Count == 0 || ExecuteEvents.GetEventHandler<IPointerClickHandler>(hits[0].gameObject) != button.gameObject)
                { return false; }
                ExecuteEvents.Execute(button.gameObject, pointer, ExecuteEvents.pointerClickHandler);
                return true;
            }, "click " + button.name);
        }

        private static async UniTask Until(Func<bool> predicate, string stage)
        {
            double deadline = Time.realtimeSinceStartupAsDouble + 35;
            do
            {
                await UniTask.NextFrame();
                if (predicate()) { return; }
            } while (Time.realtimeSinceStartupAsDouble < deadline);
            throw new TimeoutException(stage);
        }
    }
}
