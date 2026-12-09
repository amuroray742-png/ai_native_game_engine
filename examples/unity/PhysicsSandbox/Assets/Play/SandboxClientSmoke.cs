#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AiNative.Hosting;
using AiNative.Unity.Multiplayer.Acceptance;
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
        private TwoClientRun _run = null!;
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
                    if (!Application.isBatchMode) { await Capture(Path.Combine(directory, "menu.png")); }
                    await Click(_view.single);
                    return;
                }
                _output = PhysicsPlayerSmoke.Argument("-sandboxOutput")!;
                _seat = PhysicsPlayerSmoke.Argument("-sandboxSeat")!;
                _run = new TwoClientRun(_output, _seat, Owner ? "B" : "A", Until);
                string first = PhysicsPlayerSmoke.Argument("-sandboxPort1")!;
                string second = PhysicsPlayerSmoke.Argument("-sandboxPort2")!;
                await Click(_view.online);
                bool testPrediction = PhysicsPlayerSmoke.Argument("-sandboxPrediction") != null;
                if (testPrediction && Owner) { _view.lobbyDelay.value = 35; }
                _view.port.text = Owner ? first : second;
                await Click(_view.connect);
                await Until(() => Session.Welcomed && !Session.Busy, "gateway welcome");
                await Until(() => Session.UplinkMilliseconds.HasValue && _view.lobbyUplink.isActiveAndEnabled && _view.lobbyUplink.text == $"上行约 {Session.UplinkMilliseconds} ms",
                    "lobby uplink reading");
                Debug.Log("Lobby uplink: " + _view.lobbyUplink.text);
                await Room("first", Owner);
                await Until(() => Session.UplinkMilliseconds.HasValue && _view.playUplink.isActiveAndEnabled && _view.playUplink.text == $"上行约 {Session.UplinkMilliseconds} ms",
                    "in-game uplink reading");
                Debug.Log("In-game uplink: " + _view.playUplink.text);
                if (testPrediction)
                {
                    await CheckDelay(Owner ? 350 : 0);
                    _view.playDelay.value = 0;
                    await CheckDelay(0);
                }
                string original = Session.RoomId!;
                if (Owner) { await Click(_view.sphere); }
                await Until(() => Session.Bodies.Any(b => b.Id == 8), "shared sphere");
                await _run.BarrierAsync("spawn");
                if (!Owner)
                {
                    _view.target.text = "8";
                    await Click(_view.pushX);
                    await Until(() => !Session.Busy && Session.LastError == null, "confirmed push");
                }
                await _run.BarrierAsync("push");
                await Until(() => Session.Bodies.Single(b => b.Id == 8).Position.X > -1.99f, "physical motion");
                if (Owner) { await Click(_view.pause); }
                await Until(() => Session.Paused && !Session.Busy, "paused world");
                Record("paused");
                PhysicsPlayerSmoke.CheckArenaFraming(_game.ArenaFloor!.Value, (RectTransform)_view.play.transform);
                // Window screenshots need a visible player; batch runs still exercise both clients' UI.
                if (Owner && !Application.isBatchMode) { await Capture(Path.Combine(_output, "shared-world.png")); }
                await _run.BarrierAsync("paused");
                if (!Owner)
                {
                    if (_view.restart.gameObject.activeInHierarchy || _view.sphere.IsInteractable())
                    { throw new InvalidDataException("Guest or paused controls available."); }
                    await Session.SubmitAsync(SandboxAction.Restart);
                    await Until(() => !Session.Busy && Session.LastError == "HostOnly", "guest restart rejected");
                }
                await _run.BarrierAsync("denied");
                await Reconnect("paused-recovery", second, true);
                if (Owner) { await Click(_view.pause); }
                await Until(() => !Session.Paused && Session.CanAct, "resumed");
                if (!Owner)
                {
                    _view.target.text = "8";
                    await Click(_view.remove);
                }
                await Until(() => Session.Bodies.Count == 7, "shared deletion");
                await _run.BarrierAsync("deleted");
                await Reconnect("running-recovery", first, false);
                if (Owner)
                {
                    await Click(_view.restart);
                    await Click(_view.cancel);
                    if (Session.Generation != 1) { throw new InvalidDataException("Cancelled restart applied."); }
                    await Click(_view.restart);
                    await Click(_view.confirm);
                }
                await Until(() => Session.Generation == 2 && Session.Bodies.Count == 7, "fresh world");
                await _run.BarrierAsync("restarted");
                if (testPrediction)
                {
                    await CheckRandomPushWithDownlink();
                    await CheckRapidPushes();
                    await CheckSimultaneousAutoPush();
                }
                await CheckPickingAtWall();
                if (Owner) { await Click(_view.leave); await Click(_view.confirm); }
                await Until(() => Session.RoomId == null && Session.Welcomed && !Session.Busy, "return to lobby");
                await _run.BarrierAsync("lobby");
                await Room("second", !Owner);
                if (Session.RoomId == original || Session.Generation != 1 || Session.Bodies.Count != 7)
                { throw new InvalidDataException("Second room retained the first world."); }
                await _run.BarrierAsync("second-ready");
                if (testPrediction)
                {
                    _view.playDelay.value = 35;
                    await CheckDelay(350);
                    await CheckPrediction();
                    if (!Owner) { _view.playDelay.value = 0; await CheckDelay(0); }
                    await CheckObserver();
                }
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

        private async UniTask CheckPickingAtWall()
        {
            ulong previous = Session.Generation;
            await _run.BarrierAsync("wall-before-restart");
            if (Owner) { await Click(_view.restart); await Click(_view.confirm); }
            await Until(() => Session.Generation > previous && Session.CanPush && Session.Bodies.All(body => !body.Active),
                "settled ball in a fresh arena");
            await _run.BarrierAsync("wall-ready");
            if (Owner)
            {
                for (int i = 0; i < 8; i++) { await Click(_view.pushX); }
            }
            var ball = _game.transform.Find("Physics bodies/Body 2");
            float wall = _game.ArenaFloor!.Value.max.x;
            await Until(() => ball.position.x >= wall - .55f, "ball at the right wall");
            void CheckPick()
            {
                PhysicsPlayerSmoke.CheckArenaFraming(_game.ArenaFloor!.Value, (RectTransform)_view.play.transform);
                _view.target.text = "8";
                _game.HandlePointer(Camera.main.WorldToScreenPoint(ball.position));
                if (_view.target.text != "2") { throw new InvalidDataException("Cannot pick the ball against the wall."); }
            }
            CheckPick();
            if (Owner && !Application.isBatchMode && !Screen.fullScreen)
            {
                int width = Screen.width, height = Screen.height;
                int resized = width > 800 ? 720 : 900;
                Screen.SetResolution(resized, height, false);
                await Until(() => Screen.width == resized, "resized window");
                await UniTask.NextFrame(PlayerLoopTiming.LastPostLateUpdate);
                CheckPick();
                Screen.SetResolution(width, height, false);
                await Until(() => Screen.width == width, "original window width");
                await UniTask.NextFrame(PlayerLoopTiming.LastPostLateUpdate);
                CheckPick();
                await Capture(Path.Combine(_output, "wall-pick.png"));
            }
            await _run.BarrierAsync("wall-picked");
        }

        private async UniTask CheckDelay(int milliseconds)
        {
            await Until(() => _view.playDelay.value * 10 == milliseconds &&
                _view.lobbyDelay.value == _view.playDelay.value && Session.UplinkMilliseconds is long measured &&
                measured >= milliseconds && measured < milliseconds + 120, "uplink slider " + milliseconds);
            Debug.Log($"Uplink slider {milliseconds} ms: {_view.playUplink.text}");
        }

        private async UniTask CheckRandomPushWithDownlink()
        {
            if (Owner) { _view.playDownlink.value = 35; }
            await Until(() => Session.Bodies.All(body => !body.Active), "settled ball before scene click");
            var ball = _game.transform.Find("Physics bodies/Body 2");
            Vector3 start = ball.position;
            await _run.BarrierAsync("downlink-ready");
            if (Owner)
            {
                long before = Session.LastRequestSequence;
                _view.target.text = "8";
                _game.HandlePointer(Camera.main.WorldToScreenPoint(ball.position));
                if (_view.target.text != "2" || Session.LocalPrediction != null)
                { throw new InvalidDataException("Picking the ball must only select its ID."); }
                await Click(_view.randomPush);
                double clicked = Time.unscaledTimeAsDouble;
                var direction = SandboxDisplay.Vector(Session.LocalPrediction!.World.GetBodies()[1].Velocity);
                direction.y = 0;
                direction.Normalize();
                double visible = -1, ack = -1, snapshot = -1;
                float furthest = 0, pullback = 0, handoffLead = 0, atHandoff = 0;
                float? afterHandoff = null;
                var trace = new System.Text.StringBuilder("seconds,displayMeters,serverMeters,requestSequence,serverTick\n");
                do
                {
                    await UniTask.NextFrame(PlayerLoopTiming.LastPostLateUpdate);
                    double elapsed = Time.unscaledTimeAsDouble - clicked;
                    float shown = Vector3.Dot(ball.position - start, direction);
                    float authority = Vector3.Dot(SandboxDisplay.Vector(Session.Bodies[1].Position) - start, direction);
                    if (visible < 0 && shown > .001f) { visible = elapsed; }
                    if (ack < 0 && Session.LastAppliedTick.HasValue && Session.LastRequestSequence == before + 1) { ack = elapsed; }
                    if (snapshot < 0 && Session.LocalPrediction == null && authority > .001f)
                    { snapshot = elapsed; handoffLead = shown - authority; atHandoff = shown; }
                    if (snapshot >= 0 && elapsed >= snapshot + .2 && !afterHandoff.HasValue) { afterHandoff = shown; }
                    furthest = Mathf.Max(furthest, shown);
                    pullback = Mathf.Max(pullback, furthest - shown);
                    trace.AppendLine(FormattableString.Invariant($"{elapsed:F6},{shown:F6},{authority:F6},{Session.LastRequestSequence},{Session.Tick}"));
                } while (Time.unscaledTimeAsDouble < clicked + 2.5);
                File.WriteAllText(Path.Combine(_output, "downlink-click.csv"), trace.ToString());
                Debug.Log($"Random push: visible {visible:F3}s, receipt {ack:F3}s, corrected snapshot {snapshot:F3}s, lead {handoffLead:F4}m, max pullback {pullback:F4}m");
                Vector3 movement = SandboxDisplay.Vector(Session.Bodies[1].Position) - start;
                if (visible < 0 || visible >= ack || ack < .34 || snapshot < .34 ||
                    Vector3.Dot(movement.normalized, direction) < .98f || pullback > .003f ||
                    !afterHandoff.HasValue || afterHandoff.Value - atHandoff < .035f)
                { throw new InvalidDataException("Solo downlink push lost its immediate or continuous forward motion"); }
                await Click(_view.pause);
            }
            await Until(() => Session.Paused && !Session.Busy, "freeze scene click");
            if (Vector3.Distance(start, SandboxDisplay.Vector(Session.Bodies[1].Position)) < .01f)
            { throw new InvalidDataException("Random push did not move the shared ball"); }
            Record("downlink");
            await _run.BarrierAsync("downlink-confirmed");
            if (Owner) { _view.playDownlink.value = 0; }
        }

        private async UniTask CheckRapidPushes()
        {
            int previousRate = Application.targetFrameRate;
            Application.targetFrameRate = 60;
            ulong previous = Session.Generation;
            await _run.BarrierAsync("rapid-before-restart");
            if (Owner)
            {
                await Click(_view.restart);
                await Click(_view.confirm);
                _view.playDownlink.value = 35;
            }
            await Until(() => Session.Generation > previous && Session.CanAct && Session.Bodies.All(b => !b.Active),
                "fresh settled world before rapid pushes");
            await _run.BarrierAsync("rapid-ready");
            if (Owner)
            {
                var ball = _game.transform.Find("Physics bodies/Body 2");
                long before = Session.LastRequestSequence;
                float peak = ball.position.x, pullback = 0;
                var writes = new List<double>();
                double firstReceipt = -1, lastReceipt = -1;
                double start = Time.unscaledTimeAsDouble;
                var trace = new System.Text.StringBuilder("seconds,writes,requestSequence,screenX,serverX\n");
                do
                {
                    await UniTask.NextFrame(PlayerLoopTiming.LastPostLateUpdate);
                    double elapsed = Time.unscaledTimeAsDouble - start;
                    if (writes.Count < 4 && elapsed >= writes.Count * .15)
                    {
                        await Session.SubmitAsync(SandboxAction.PushX, 2);
                        writes.Add(Time.unscaledTimeAsDouble - start);
                    }
                    if (Session.LastRequestSequence > before && firstReceipt < 0) { firstReceipt = elapsed; }
                    if (Session.LastRequestSequence == before + 4 && lastReceipt < 0) { lastReceipt = elapsed; }
                    peak = Mathf.Max(peak, ball.position.x);
                    pullback = Mathf.Max(pullback, peak - ball.position.x);
                    trace.AppendLine(FormattableString.Invariant($"{elapsed:F6},{writes.Count},{Session.LastRequestSequence},{ball.position.x:F6},{Session.Bodies[1].Position.X:F6}"));
                } while (Time.unscaledTimeAsDouble - start < 2.5);
                File.WriteAllText(Path.Combine(_output, "rapid-push.csv"), trace.ToString());
                Debug.Log($"Rapid push: second write {writes[1]:F3}s, fourth write {writes[3]:F3}s, first receipt {firstReceipt:F3}s, fourth receipt {lastReceipt:F3}s, max pullback {pullback:F4}m");
                if (writes[1] >= firstReceipt || writes[3] - writes[0] > .5 || lastReceipt < firstReceipt ||
                    Session.LastError != null || ball.position.x < 1 || pullback > .003f)
                { throw new InvalidDataException("Four rapid pushes must go out on time and keep rolling forward."); }
                await Click(_view.pause);
            }
            await Until(() => Session.Paused && !Session.Busy, "freeze rapid pushes");
            Record("rapid");
            await _run.BarrierAsync("rapid-confirmed");
            Application.targetFrameRate = previousRate;
            if (Owner) { _view.playDownlink.value = 0; }
        }

        private async UniTask CheckSimultaneousAutoPush()
        {
            if (Owner) { _view.playDownlink.value = 35; await Click(_view.pause); }
            await Until(() => !Session.Paused && Session.CanPush, "resume for automatic pushes");
            _view.target.text = "2";
            await _run.BarrierAsync("auto-ready");
            long before = Session.LastRequestSequence;
            await Click(_view.autoPush);
            await Until(() => Session.LastRequestSequence >= before + 3, "three automatic pushes confirmed");
            await _run.BarrierAsync("auto-both-pushing");
            await Click(_view.autoPush);
            await Until(() => Session.CanAct && !Session.Busy, "all automatic pushes confirmed");
            if (Session.LastError != null) { throw new InvalidDataException(Session.LastError); }
            Debug.Log($"Automatic pushes confirmed for body 2: {Session.LastRequestSequence - before}");
            await _run.BarrierAsync("auto-stopped");
            if (Owner) { await Click(_view.pause); }
            await Until(() => Session.Paused && !Session.Busy, "freeze after automatic pushes");
            Record("auto");
            await _run.BarrierAsync("auto-confirmed");
            if (Owner) { _view.playDownlink.value = 0; }
        }

        private async UniTask ArrangeBallAndBox()
        {
            // The second room is hosted by B. Its fourth physics input spawns a box at x=1,
            // just to the right of the initial ball at x=0, without changing the shipped scene.
            if (Owner)
            {
                for (int i = 0; i < 3; ++i)
                {
                    await Session.SubmitAsync(SandboxAction.PushX, 900);
                    await Until(() => !Session.Busy && Session.LastError == "UnknownBody", "reject missing body");
                }
                await Click(_view.box);
            }
            await Until(() => Session.Bodies.Count == 8 && Session.Bodies[7].Position.Y < 0.46f &&
                Session.Bodies.All(body => !body.Active), "settled ball and box");
        }

        private async UniTask CheckPrediction()
        {
            await ArrangeBallAndBox();
            var ball = _game.transform.Find("Physics bodies/Body 2");
            var box = _game.transform.Find("Physics bodies/Body 8");
            float startBall = ball.position.y, startBox = box.position.x;
            await _run.BarrierAsync("prediction-ready");
            _view.target.text = "2";
            long before = Session.LastRequestSequence;
            long issued = DateTime.UtcNow.Ticks;
            await Click(Owner ? _view.pushX : _view.pushY);
            await Until(() => Owner ? box.position.x > startBox + 0.001f : ball.position.y > startBall + 0.001f, "visible prediction");
            long visible = DateTime.UtcNow.Ticks;
            if (Session.LastRequestSequence != before || (Owner && Session.Bodies[7].Position.X > startBox + 0.001f))
            { throw new InvalidDataException("Motion first appeared after authority arrived."); }
            await Until(() => !Session.Busy && Session.LastRequestSequence == before + 1 && Session.LastError == null, "authoritative push");
            long ack = DateTime.UtcNow.Ticks;
            long applied = Session.LastAppliedTick!.Value;
            await _run.BarrierAsync("both-confirmed");
            if (!Owner) { await Click(_view.pause); }
            await Until(() => Session.Paused && !Session.Busy, "freeze corrected collision");
            string digest = JsonData.Hash(SandboxWire.EncodeWorld(Session.Bodies, Session.Generation, true, prediction: true).ToByteArray());
            double settle = Time.realtimeSinceStartupAsDouble + 1;
            while (Time.realtimeSinceStartupAsDouble < settle &&
                (Vector3.Distance(ball.position, SandboxDisplay.Vector(Session.Bodies[1].Position)) > 0.001f ||
                 Vector3.Distance(box.position, SandboxDisplay.Vector(Session.Bodies[7].Position)) > 0.001f))
            { await UniTask.NextFrame(); }
            float error = Math.Max(Vector3.Distance(ball.position, SandboxDisplay.Vector(Session.Bodies[1].Position)),
                Vector3.Distance(box.position, SandboxDisplay.Vector(Session.Bodies[7].Position)));
            if (error > 0.001f || visible >= ack)
            { throw new InvalidDataException("Predicted presentation failed to settle on the authority."); }
            File.WriteAllBytes(Path.Combine(_output, "prediction-" + _seat + ".json"), JsonData.Bytes(writer =>
            {
                writer.WriteStartObject();
                writer.WriteNumber("issuedUtcTicks", issued); writer.WriteNumber("visibleUtcTicks", visible);
                writer.WriteNumber("ackUtcTicks", ack); writer.WriteNumber("appliedAtTick", applied);
                writer.WriteNumber("tick", Session.Tick!.Value); writer.WriteString("authority", digest);
                writer.WriteNumber("positionError", error); writer.WriteEndObject();
            }));
            await _run.BarrierAsync("prediction-complete");
        }

        private async UniTask CheckObserver()
        {
            if (!Owner) { await Click(_view.restart); await Click(_view.confirm); }
            await Until(() => Session.Generation == 2 && Session.CanAct, "new observer trial");
            await ArrangeBallAndBox();
            var ball = _game.transform.Find("Physics bodies/Body 2");
            var box = _game.transform.Find("Physics bodies/Body 8");
            float initialX = ball.position.x, initialBox = box.position.x;
            await _run.BarrierAsync("observer-ready");
            if (Owner)
            {
                // Inject a sudden extra 150 ms after the clock has adapted to 350 ms.
                // The observer trial specifically needs a late revision, including with target-step scheduling.
                _view.playDelay.value = 50;
                _view.target.text = "2";
                await Click(_view.pushX);
            }
            else
            {
                await Until(() => Session.MotionFrame!.Trails.Any(t => t.Id == 2 && t.SettledB > 0),
                    "remote push trajectory"); // B created this room (seat 0), so A occupies seat 1.
                // Sample after Draw so each pose and timestamp belong to the same rendered frame.
                await UniTask.Yield(PlayerLoopTiming.LastPostLateUpdate);
                double start = Time.unscaledTimeAsDouble, lastTime = start;
                float lastX = ball.position.x, first = lastX - initialX;
                float gap = Session.Bodies[1].Position.X - initialX;
                var trail = Session.MotionFrame!.Trails.Single(t => t.Id == 2);
                long lateBy = trail.SettledB - trail.PushedB;
                float peak = 0;
                double ballTime = -1, boxTime = -1;
                while (Time.unscaledTimeAsDouble < start + 2.8)
                {
                    await UniTask.NextFrame(PlayerLoopTiming.LastPostLateUpdate);
                    double now = Time.unscaledTimeAsDouble;
                    if (now <= lastTime) { continue; }
                    float x = ball.position.x;
                    peak = Math.Max(peak, (x - lastX) / (float)(now - lastTime));
                    if (ballTime < 0 && x > initialX + .001f) { ballTime = now - start; }
                    if (boxTime < 0 && box.position.x > initialBox + .001f) { boxTime = now - start; }
                    lastTime = now;
                    lastX = x;
                }
                if (lateBy <= 0 || gap <= .02f || first > gap * .5f || peak > 1.6f || ballTime < 0 || boxTime <= ballTime)
                { throw new InvalidDataException($"Remote push: first={first}, authority={gap}, peak={peak}, ball={ballTime}, box={boxTime}"); }
                File.WriteAllBytes(Path.Combine(_output, "observer-B.json"), JsonData.Bytes(writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("lateBySteps", lateBy);
                    writer.WriteNumber("authorityTravelAtReceipt", gap); writer.WriteNumber("displayTravelAtReceipt", first);
                    writer.WriteNumber("peakBallMetersPerSecond", peak); writer.WriteNumber("ballMotionAfterSeconds", ballTime);
                    writer.WriteNumber("boxMotionAfterSeconds", boxTime); writer.WriteEndObject();
                }));
            }
            await _run.BarrierAsync("observer-complete");
        }

        private async UniTask Room(string name, bool create)
        {
            string invitation = name + "-invite";
            if (create)
            {
                await Click(_view.create);
                await Until(() => Session.RoomId != null && !Session.Busy, "created " + name);
                await Click(_view.copy);
                _run.Publish(invitation, GUIUtility.systemCopyBuffer);
            }
            else
            {
                _view.code.text = await _run.ReadAsync(invitation);
                await Click(_view.join);
            }
            await Until(() => Session.CanAct && Session.Bodies.Count >= 7, "both players " + name);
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
            await _run.BarrierAsync(stage);
        }

        private void Record(string stage)
        {
            foreach (var body in Session.Bodies)
            {
                var item = GameObject.Find("Body " + body.Id);
                if (item == null) { throw new InvalidDataException("Missing displayed body " + body.Id); }
                // Moving bodies show their authoritative poses when the world is paused.
                if (!body.Dynamic) { continue; }
                if (Vector3.Distance(item.transform.position, SandboxDisplay.Vector(body.Position)) > .0001f ||
                    Quaternion.Angle(item.transform.rotation, SandboxDisplay.Rotation(body.Rotation)) > .1f)
                { throw new InvalidDataException("Displayed pose differs for body " + body.Id); }
            }
            var bytes = SandboxWire.EncodeWorld(Session.Bodies, Session.Generation, Session.Paused);
            File.WriteAllText(Marker(stage + "-world", _seat), Session.Tick + "/" + JsonData.Hash(bytes.ToByteArray()));
        }
        private string Marker(string stage, string seat) => Path.Combine(_output, stage + "-" + seat);
        private void Signal(string stage) => File.WriteAllText(Marker(stage, _seat), "ok");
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
            // Allow UI and network callbacks to run before sampling the next action.
            await UniTask.NextFrame();
            await TwoClientRun.WaitUntilAsync(predicate, stage, 35);
        }
    }
}
