using System.Collections;
using System.Linq;
using System.Threading;
using AiNative.Input;
using AiNative.Unity.Input;
using AiNative.UnityCore.Input.UI;
using AiNative.UnityCore.Input;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace InputAcceptance
{
    public partial class DeviceTests : InputTestFixture
    {
        private readonly ButtonAction _jump = new("jump");
        private readonly VectorAction _move = new("move");
        private readonly PointerAction _point = new("point");
        private InputDocument Defaults() => new()
        {
            SchemaVersion = 1,
            Actions = new[]
            {
                new ActionDefinition { Id = "jump", Symbol = "Jump", Kind = "Button", Context = "Gameplay" },
                new ActionDefinition { Id = "move", Symbol = "Move", Kind = "Vector2", Context = "Gameplay" },
                new ActionDefinition { Id = "point", Symbol = "Point", Kind = "Pointer", Context = "Gameplay" }
            },
            Bindings = new[]
            {
                new BindingDefinition { ActionId = "jump", BindingId = "jump.key", Device = "Keyboard", Control = "Space" },
                new BindingDefinition { ActionId = "jump", BindingId = "jump.pad", Device = "Gamepad", Control = "ButtonSouth" },
                new BindingDefinition { ActionId = "move", BindingId = "move.pad", Device = "Gamepad", Control = "LeftStick" },
                new BindingDefinition { ActionId = "move", BindingId = "move.touch", Device = "Virtual", Control = "MoveStick" },
                new BindingDefinition { ActionId = "point", BindingId = "point.mouse", Device = "Mouse", Control = "Pointer" },
                new BindingDefinition { ActionId = "point", BindingId = "point.touch", Device = "Touchscreen", Control = "Pointer" }
            }
        };

        private DeviceInput Create() => new(new InputProfiles(Defaults()).Effective, new InputActionKey[] { _jump, _move, _point });

        [UnityTest]
        public IEnumerator ReadingLastDeviceTimeDoesNotResample()
        {
            using var devices = Create();
            devices.Sample();
            double time = devices.Now;
            yield return null;
            Assert.AreEqual(time, devices.Now, "Reading the last timestamp must not sample the engine.");
            devices.Sample();
            Assert.Greater(devices.Now, time);
            devices.Interrupt("Exit");
            Assert.GreaterOrEqual(devices.Now, time);
        }

        [Test]
        public void TrialRetunesAnalogAndVirtualSticksAndReverts()
        {
            Gamepad pad = InputSystem.AddDevice<Gamepad>();
            using var devices = Create();
            var profile = new InputProfiles(Defaults());
            var candidate = profile.Defaults;
            candidate.Parameters = new[]
            {
                new DeviceParameters { ActionId = "move", Device = "Virtual", Sensitivity = .5f },
                new DeviceParameters { ActionId = "move", Device = "Gamepad", DeadZone = .6f, Sensitivity = 1 }
            };
            Set(pad.leftStick, Vector2.right * .5f);
            Assert.Greater(devices.Sample().Read(_move).X, .4f);
            profile.Reload(candidate, true);
            devices.UpdatePaths(profile.Effective);
            devices.Stick("MoveStick", Vector2.up);
            Assert.AreEqual(.5f, devices.Sample().Read(_move).Y);
            devices.Stick("MoveStick", Vector2.zero);
            Assert.AreEqual(0, devices.Sample().Read(_move).X);
            Set(pad.leftStick, Vector2.right * .8f);
            Assert.Greater(devices.Sample().Read(_move).X, .7f);
            Set(pad.leftStick, Vector2.zero);
            profile.Revert();
            devices.UpdatePaths(profile.Effective);
            Set(pad.leftStick, Vector2.right * .5f);
            Assert.Greater(devices.Sample().Read(_move).X, .4f);
            devices.Stick("MoveStick", Vector2.up);
            Assert.AreEqual(1, devices.Sample().Read(_move).Y);
        }

        [Test]
        public void DigitPathBindsAndUnrelatedEditsKeepPendingPress()
        {
            Keyboard keyboard = InputSystem.AddDevice<Keyboard>();
            using var devices = Create();
            var profile = new InputProfiles(Defaults());
            profile.Rebind("jump.key", "<Keyboard>/digit1");
            devices.UpdatePaths(profile.Effective);
            Press(keyboard.digit1Key);
            Assert.True(devices.Sample().WasPressed(_jump));
            profile.Rebind("move.pad", "RightStick");
            devices.UpdatePaths(profile.Effective);
            Assert.True(devices.Sample().Read(_jump).Held);
            Assert.True(devices.Player.Buffer.TryConsume(_jump));
        }

        [Test]
        public void RebindingCancelsHeldKeysAndRequiresANewPress()
        {
            Keyboard keyboard = InputSystem.AddDevice<Keyboard>();
            using var devices = Create();
            Press(keyboard.spaceKey);
            Press(keyboard.jKey);
            Assert.True(devices.Sample().WasPressed(_jump));
            var profiles = new InputProfiles(Defaults());
            profiles.Rebind("jump.key", "J");
            devices.UpdatePaths(profiles.Effective);
            Assert.False(devices.Sample().Read(_jump).Held);
            Assert.AreEqual(0, devices.Player.Buffer.Pending(_jump));
            Release(keyboard.spaceKey);
            Release(keyboard.jKey);
            Assert.False(devices.Sample().WasPressed(_jump));
            Press(keyboard.jKey);
            Assert.True(devices.Sample().WasPressed(_jump));
            profiles.Clear("jump.key");
            devices.UpdatePaths(profiles.Effective);
            Release(keyboard.jKey);
            Press(keyboard.jKey);
            Assert.False(devices.Sample().Read(_jump).Held);
            profiles.Reset();
            devices.UpdatePaths(profiles.Effective);
            Press(keyboard.spaceKey);
            Assert.True(devices.Sample().WasPressed(_jump));
        }

        [UnityTest]
        public IEnumerator ReplaysMappedKeysThroughVirtualDevice()
        {
            InputRecording Record(DeviceInput device) => new InputRecording
            {
                Configuration = "fixture", Start = "Neutral", Layout = "keys",
                Width = Screen.width, Height = Screen.height, Records = device.Player.History.Copy()
            };
            InputRecording tape;
            using (DeviceInput input = Create())
            {
                input.Player.History = new InputHistory();
                Keyboard keyboard = InputSystem.AddDevice<Keyboard>();
                Press(keyboard.spaceKey);
                yield return null;
                Assert.True(input.Sample().WasPressed(_jump));
                Release(keyboard.spaceKey);
                yield return null;
                input.Sample();
                tape = Record(input);
                InputSystem.RemoveDevice(keyboard);
            }
            using DeviceInput replay = Create();
            replay.Player.History = new InputHistory();
            using var device = new DevicePlayback(tape, "fixture", "keys");
            double time = replay.Now;
            for (int i = 0; i < 10 && !device.Finished; i++)
            {
                device.Advance(time + i);
                yield return null;
                replay.Sample();
            }
            Assert.True(device.Finished && device.Result.Matched);
            Assert.True(replay.Player.Buffer.TryConsume(_jump));
            var comparison = InputReplay.Devices(tape, Record(replay));
            Assert.True(comparison.Matched, comparison.Reason);
        }

        [UnityTest]
        public IEnumerator TextFocusExcludesKeyboardEvents()
        {
            Keyboard keyboard = InputSystem.AddDevice<Keyboard>();
            using DeviceInput input = Create();
            var root = new GameObject("Events", typeof(EventSystem));
            using var bridge = new InputUiBridge(root.GetComponent<EventSystem>(), input, Defaults());
            try
            {
                bridge.TextFocus(true);
                input.Player.History = new InputHistory();
                Press(keyboard.spaceKey);
                yield return null;
                Release(keyboard.spaceKey);
                yield return null;
                Assert.False(input.Sample().WasPressed(_jump));
                var rows = input.Player.History.Copy();
                Assert.True(rows.Any(e => e.Stage == InputStage.Redacted));
                Assert.False(rows.Any(e => e.Stage == InputStage.Mapped || e.Stage == InputStage.Device));
                Assert.True(input.Player.History.Incomplete);
            }
            finally { Object.Destroy(root); }
        }

        [Test]
        public void TapsAndDisconnect()
        {
            Keyboard keyboard = InputSystem.AddDevice<Keyboard>();
            Gamepad pad = InputSystem.AddDevice<Gamepad>();
            using DeviceInput input = Create();
            Press(keyboard.spaceKey);
            Release(keyboard.spaceKey);
            Assert.That(input.Sample().Read(_jump).Presses, Is.EqualTo(1));
            Set(pad.leftStick, new Vector2(.8f, 0));
            Assert.That(input.Sample().Read(_move).X, Is.GreaterThan(.6f));
            InputSystem.RemoveDevice(pad);
            Assert.That(input.Sample().Read(_move).X, Is.Zero);
            Assert.That(input.ExportActions(), Does.Contain("jump.key"));
        }

        [Test]
        public void PointerCallbackCanAdvanceDeviceTimeBeforeThePointerIsEnqueued()
        {
            Touchscreen screen = InputSystem.AddDevice<Touchscreen>();
            using var input = Create();
            input.Pointers.Pointer += _ => input.Stick("MoveStick", Vector2.up);
            BeginTouch(1, new Vector2(30, 40), screen: screen);
            InputFrame frame = input.Sample();
            Assert.AreEqual(1, frame.Read(_move).Y);
            Assert.AreEqual(1, frame.Read(_point)?.Id);
        }

        [Test]
        public void LateExitCannotMoveTheDeviceClockBackwards()
        {
            using var input = Create();
            double previous = input.SampleTime() + 60;
            // 模拟 Play 退出重置时钟前的末次采样，无需修改全局引擎时间。
            var time = typeof(DeviceInput).GetField("_time",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            time.SetValue(input, previous);
            input.Interrupt("Exit");
            Assert.AreEqual(previous, input.Now);
            Assert.AreEqual(previous, input.SampleTime());
        }

        [Test]
        public void OnlyTheOriginatingMouseCanReleaseACapturedPointer()
        {
            Mouse first = InputSystem.AddDevice<Mouse>();
            Mouse second = InputSystem.AddDevice<Mouse>();
            using DeviceInput input = Create();
            Press(first.leftButton);
            Assert.That(input.Pointers.Count, Is.EqualTo(1));
            Press(second.leftButton);
            Release(second.leftButton);
            Assert.That(input.Pointers.Count, Is.EqualTo(1));
            Release(first.leftButton);
            Assert.That(input.Pointers.Count, Is.Zero);
        }

        [Test]
        public void TouchOwnershipAndVirtualStick()
        {
            Touchscreen screen = InputSystem.AddDevice<Touchscreen>();
            using DeviceInput input = Create();
            input.ResolveOwner = (_, p) => p.x < 100 ? "Stick" : "Scene";
            BeginTouch(1, new Vector2(30, 40), screen: screen);
            BeginTouch(2, new Vector2(200, 40), screen: screen);
            Assert.That(input.Pointers.Count, Is.EqualTo(2));
            input.Stick("MoveStick", Vector2.up);
            InputFrame frame = input.Sample();
            Assert.That(frame.Read(_move).Y, Is.EqualTo(1));
            Assert.That(frame.Read(_point)?.Id, Is.EqualTo(2));
            input.Interrupt("LostFocus");
            Assert.That(input.Pointers.Count, Is.Zero);
            Assert.That(input.Sample().Read(_move).Y, Is.Zero);
        }

        [Test]
        public void LifecycleIsRestartable()
        {
            var module = new InputModule(Create);
            module.Initialize(null, CancellationToken.None).GetAwaiter().GetResult();
            DeviceInput first = module.Current;
            module.Shut(null);
            module.Initialize(null, CancellationToken.None).GetAwaiter().GetResult();
            Assert.That(module.Current, Is.Not.SameAs(first));
            module.Shut(null);
        }

        [UnityTest]
        public IEnumerator NavigationCompositeAndModalCancel()
        {
            Keyboard keyboard = InputSystem.AddDevice<Keyboard>();
            InputDocument doc = Defaults();
            doc.Actions = doc.Actions.Append(new ActionDefinition
                { Id = "navigate", Symbol = "Navigate", Kind = "Vector2", Context = "UI" }).ToArray();
            doc.Bindings = doc.Bindings.Concat(new[] { "Up", "Down", "Left", "Right" }.Select(part =>
                new BindingDefinition { ActionId = "navigate", BindingId = "nav." + part, Group = "arrows",
                    Device = "Keyboard", Control = part + "Arrow", Part = part })).ToArray();
            doc.Actions = doc.Actions.Append(new ActionDefinition
                { Id = "confirm", Symbol = "Confirm", Kind = "Button", Context = "UI" }).ToArray();
            doc.Bindings = doc.Bindings.Append(new BindingDefinition
                { ActionId = "confirm", BindingId = "ui.key", Device = "Keyboard", Control = "Enter" }).ToArray();
            var nav = new VectorAction("navigate");
            var confirm = new ButtonAction("confirm");
            using var input = new DeviceInput(new InputProfiles(doc).Effective, new InputActionKey[] { _jump, _move, _point, nav, confirm });
            var root = new GameObject("Navigation", typeof(EventSystem));
            using var bridge = new InputUiBridge(root.GetComponent<EventSystem>(), input, doc);
            try
            {
                yield return null;
                Press(keyboard.upArrowKey);
                yield return null;
                Assert.That(keyboard.upArrowKey.isPressed, Is.True);
                Assert.That(input.Sample().Read(nav).Y, Is.GreaterThan(.9f));
                Assert.That(root.GetComponent<UnityEngine.InputSystem.UI.InputSystemUIInputModule>().move.action.ReadValue<Vector2>().y, Is.GreaterThan(.9f));
                Release(keyboard.upArrowKey);
                int taps = 0;
                input.Pointers.Gesture += _ => taps++;
                input.Pointers.Down(99, "Scene", System.Numerics.Vector2.Zero, input.Now);
                input.Pointers.Up(99, System.Numerics.Vector2.Zero, input.Now);
                using (bridge.Block("Menu"))
                {
                    Assert.That(input.ResolveOwner(0, Vector2.zero), Is.Not.EqualTo("Scene"));
                }
                input.Pointers.Advance(input.Now + 1);
                Assert.That(taps, Is.Zero);
            }
            finally { Object.Destroy(root); }
        }

        [UnityTest]
        public IEnumerator SubmitDoesNotAlsoJump()
        {
            Gamepad pad = InputSystem.AddDevice<Gamepad>();
            var confirm = new ButtonAction("confirm");
            InputDocument doc = Defaults();
            doc.Actions = doc.Actions.Append(new ActionDefinition
                { Id = "confirm", Symbol = "Confirm", Kind = "Button", Context = "UI" }).ToArray();
            doc.Bindings = doc.Bindings.Append(new BindingDefinition
                { ActionId = "confirm", BindingId = "ui.pad", Device = "Gamepad", Control = "ButtonSouth" }).ToArray();
            using var input = new DeviceInput(new InputProfiles(doc).Effective, new InputActionKey[] { _jump, _move, _point, confirm });
            var root = new GameObject("Events", typeof(EventSystem));
            var target = new GameObject("Target", typeof(RectTransform), typeof(Button));
            EventSystem system = root.GetComponent<EventSystem>();
            using var bridge = new InputUiBridge(system, input, doc);
            try
            {
                yield return null;
                int clicks = 0;
                target.GetComponent<Button>().onClick.AddListener(() => clicks++);
                system.SetSelectedGameObject(target);
                Press(pad.buttonSouth);
                yield return null;
                InputFrame frame = input.Sample();
                Assert.That(frame.WasPressed(confirm));
                Assert.That(clicks, Is.EqualTo(1));
                Assert.That(frame.WasPressed(_jump), Is.False);
                Assert.That(input.Player.Buffer.TryConsume(_jump), Is.False);
                Release(pad.buttonSouth);
                yield return null;
                system.SetSelectedGameObject(null);
                Press(pad.buttonSouth);
                yield return null;
                Assert.That(input.Sample().WasPressed(_jump));
            }
            finally
            {
                Object.Destroy(target);
                Object.Destroy(root);
            }
        }

        [UnityTest]
        public IEnumerator UiCapturesPressAndPointer()
        {
            Keyboard keyboard = InputSystem.AddDevice<Keyboard>();
            Mouse mouse = InputSystem.AddDevice<Mouse>();
            using DeviceInput input = Create();
            var root = new GameObject("InputUI", typeof(EventSystem));
            var canvas = new GameObject("Canvas", typeof(Canvas), typeof(GraphicRaycaster));
            canvas.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
            var window = new GameObject("Dialog", typeof(RectTransform), typeof(Image), typeof(Button));
            window.transform.SetParent(canvas.transform, false);
            window.GetComponent<RectTransform>().sizeDelta = new Vector2(300, 300);
            int clicks = 0;
            window.GetComponent<Button>().onClick.AddListener(() => clicks++);
            using var bridge = new InputUiBridge(root.GetComponent<EventSystem>(), input, Defaults());
            try
            {
                yield return null;
                using (bridge.Block("Dialog"))
                {
                    Press(keyboard.spaceKey);
                    yield return null;
                }
                InputFrame blocked = input.Sample();
                Assert.That(blocked.EventCount, Is.GreaterThan(0));
                Assert.That(blocked.EventAt(0).Reason, Is.EqualTo("Dialog"));
                Assert.That(blocked.WasPressed(_jump), Is.False);
                Release(keyboard.spaceKey);
                yield return null;
                Set(mouse.position, new Vector2(Screen.width / 2f, Screen.height / 2f));
                Press(mouse.leftButton);
                yield return null;
                Release(mouse.leftButton);
                yield return null;
                Assert.That(clicks, Is.EqualTo(1));
                Assert.That(input.Sample().Read(_point), Is.Null);
            }
            finally
            {
                Object.Destroy(root);
                Object.Destroy(canvas);
            }
        }
    }
}
