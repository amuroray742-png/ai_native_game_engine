using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using AiNative.UnityCore.Input.UI;
using AiNative.UnityCore.Assets;
using AiNative.UnityCore.Exceptions;
using AiNative.UnityCore.Interfaces;
using AiNative.UnityCore.UI;
using Cysharp.Threading.Tasks;
using AiNative.Examples.PhysicsPlay;
using AiNative.Physics.Jolt;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using Phase = UnityEngine.InputSystem.TouchPhase;

namespace AiNative.Examples.PhysicsPlayTests
{
    public sealed class SandboxMenuTests
    {
        private static GameObject CreateProfileFixture()
        {
            // 档案测试只装配映射，不与场景争用当前 EventSystem。
            var root = new GameObject("Profile fixture");
            root.SetActive(false);
            root.AddComponent<EventSystem>();
            return root;
        }

        [UnityTest]
        public IEnumerator OptionalModulesReleaseOldDevicesAndProfilePreferences() => UniTask.ToCoroutine(async () =>
        {
            string id = System.Guid.NewGuid().ToString("N");
            string profile = "A";
            // 测试在球赛场景之间执行，隔离注册表，避免替换场景持有的全局服务。
            var core = (AiNative.UnityCore.Core)System.Activator.CreateInstance(typeof(AiNative.UnityCore.Core), nonPublic: true);
            var input = new AiNative.UnityCore.Input.InputModule(() =>
                new AiNative.Unity.Input.DeviceInput(
                    JsonUtility.FromJson<AiNative.Input.InputDocument>(Resources.Load<TextAsset>("AiNativeInput").text),
                    GameActions.All));
            var languages = new AiNative.UnityCore.Localization.LanguageModule(() =>
                new AiNative.Unity.Localization.GameLanguage(id, profileId: profile));
            var root = CreateProfileFixture();
            var events = root.GetComponent<EventSystem>();
            try
            {
                core.RegisterModule(input).RegisterModule(languages);
                await core.RunAsync();
                Assert.AreSame(input, core.GetModule<AiNative.UnityCore.Input.IPlayerInput>());
                Assert.AreSame(languages, core.GetModule<AiNative.UnityCore.Localization.IGameLanguage>());
                var oldDevice = input.Current;
                var oldLanguage = languages.Current;
                string initial = oldLanguage.Current;
                int changes = 0;
                oldLanguage.Changed += () => changes++;
                oldLanguage.SelectNext();
                string saved = oldLanguage.Current;
                Assert.AreNotEqual(initial, saved);
                using (var a = new GameInput(events, GameActions.All, id, profile))
                {
                    var edits = a.Profiles;
                    edits.Clear(edits.Effective.Bindings.First(row => row.Device == "Keyboard").BindingId);
                    a.ApplyEdit(edits);
                    a.SavePreferences();
                }
                // Unity 在帧末销毁旧输入模块，退役时就必须停用。
                Assert.IsFalse(events.GetComponent<BaseInputModule>().enabled);
                await UniTask.NextFrame();
                profile = "B";
                await core.RestartAsync();
                Assert.IsTrue(oldDevice.IsDisposed);
                Assert.IsFalse(oldLanguage.Select(initial, remember: true));
                Assert.AreNotSame(oldDevice, input.Current);
                Assert.AreEqual(initial, languages.Current.Current);
                languages.Current.SelectNext();
                Assert.AreEqual(1, changes);
                using (var b = new GameInput(events, GameActions.All, id, profile))
                {
                    Assert.IsEmpty(b.Profiles.Save().Overrides);
                }
                await UniTask.NextFrame();
                using var restored = new AiNative.Unity.Localization.GameLanguage(id, profileId: "A");
                Assert.AreEqual(saved, restored.Current);
                using var restoredInput = new GameInput(events, GameActions.All, id, "A");
                Assert.AreEqual(1, restoredInput.Profiles.Save().Overrides.Length);
            }
            finally
            {
                await core.CloseAsync();
                Object.DestroyImmediate(root);
                foreach (string name in new[] { "A", "B" })
                {
                    PlayerPrefs.DeleteKey($"AiNative.Language.Profile.{id.Length}.{id}.{name}");
                    PlayerPrefs.DeleteKey($"AiNative.Input.Profile.{id.Length}.{id}.{name}.v1");
                }
            }
        });

        [Test]
        public void DisposingDuringPreferenceNotificationStopsBothOldListenerLists()
        {
            var root = CreateProfileFixture();
            try
            {
                using var game = new GameInput(root.GetComponent<EventSystem>(), GameActions.All, "ListenerFixture");
                using var language = new AiNative.Unity.Localization.GameLanguage("ListenerFixture");
                int inputCalls = 0;
                int languageCalls = 0;
                game.BindingsChanged += game.Dispose;
                game.BindingsChanged += () => inputCalls++;
                language.Changed += language.Dispose;
                language.Changed += () => languageCalls++;
                game.ApplyEdit(game.Profiles);
                Assert.IsTrue(language.Select(language.Languages.First(name => name != language.Current)));
                CollectionAssert.AreEqual(new[] { 0, 0 }, new[] { inputCalls, languageCalls });
            }
            finally
            {
                Object.DestroyImmediate(root);
            }
        }

        [Test]
        public void RetiredInputCannotSaveBindingsIntoTheNextProfile()
        {
            var root = CreateProfileFixture();
            try
            {
                int writes = 0;
                using var input = new GameInput(root.GetComponent<EventSystem>(), GameActions.All, "InputProfileFixture");
                input.RememberBindings = _ => { writes++; return System.Threading.Tasks.Task.FromResult(true); };
                input.Dispose();
                Assert.Throws<System.ObjectDisposedException>(() => { _ = input.SavePreferences(); });
                Assert.Throws<System.ObjectDisposedException>(() => input.InstallProfile(input.Profiles));
                Assert.Zero(writes);
                Assert.IsNull(input.RememberBindings);
            }
            finally
            {
                Object.DestroyImmediate(root);
            }
        }

        // 仅隔离验收中的虚拟设备用例需要脱离 Game 视图焦点。保留真实事件队列和 uGUI 命中流程。
        private sealed class VirtualInputScope : System.IDisposable
        {
#if UNITY_EDITOR
            private readonly InputSettings _settings;
            private readonly InputSettings.EditorInputBehaviorInPlayMode _routing;
            private readonly InputSettings.BackgroundBehavior _background;

            public VirtualInputScope()
            {
                if (string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("AINATIVE_ISOLATED_CATALOG"))) { return; }
                // 替换整个 settings 会让 Input System 销毁当前的临时配置。只保存并还原两项值。
                _settings = InputSystem.settings;
                _routing = _settings.editorInputBehaviorInPlayMode;
                _background = _settings.backgroundBehavior;
                _settings.editorInputBehaviorInPlayMode = InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView;
                _settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
            }
#endif

            public void Dispose()
            {
#if UNITY_EDITOR
                if (_settings == null) { return; }
                _settings.backgroundBehavior = _background;
                _settings.editorInputBehaviorInPlayMode = _routing;
#endif
            }
        }

#if UNITY_EDITOR
        [UnityTest]
        public IEnumerator LanguageSwitchUpdatesTheMenuScoreAndExitDialog()
        {
            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            yield return Window<SandboxFrontView>();
            var view = Object.FindFirstObjectByType<SandboxFrontView>();
            var language = Object.FindFirstObjectByType<SandboxApplication>().Language;
            const string preference = "AiNative.Language.PhysicsSandbox";
            bool saved = PlayerPrefs.HasKey(preference);
            string original = PlayerPrefs.GetString(preference);
            try
            {
                Assert.IsTrue(language.BusinessReady);
                Assert.AreEqual(TextKeys.Online, view.online.GetComponentInChildren<AiNative.Unity.Localization.LocalizedLabel>().Key);
                language.Select("zh-CN");
                var button = view.menu.transform.Find("Language").GetComponent<Button>();
                yield return ArenaSmokeUi.Click(button).ToCoroutine();
                Assert.AreEqual("en", language.Current);
                Assert.AreEqual("Multiplayer", view.online.GetComponentInChildren<Text>().text);
                var folder = System.Environment.GetEnvironmentVariable("AINATIVE_PHYSICS_EVIDENCE");
                if (!string.IsNullOrEmpty(folder))
                {
                    yield return new WaitForEndOfFrame();
                    var image = ScreenCapture.CaptureScreenshotAsTexture();
                    File.WriteAllBytes(Path.Combine(folder, "menu-en.png"), image.EncodeToPNG());
                    Object.Destroy(image);
                }
                view.single.onClick.Invoke();
                var game = Object.FindFirstObjectByType<SandboxFrontend>();
                var match = game.Local;
                StringAssert.Contains("You", view.lives[0].text);
                Assert.AreEqual("Solo match", view.arenaStatus.text);
                view.arenaLeave.onClick.Invoke();
                Assert.AreEqual("Exit this match?", view.question.text);
                language.Select("zh-CN");
                Assert.AreEqual("确定退出这场球赛？", view.question.text);
                Assert.AreSame(match, game.Local);
                Assert.True(view.dialog.activeInHierarchy);
                view.cancel.onClick.Invoke();
                StringAssert.Contains("我", view.lives[0].text);
                view.arenaLeave.onClick.Invoke();
                view.confirm.onClick.Invoke();
                yield return WaitForMenu(view);
                Assert.AreEqual(0u, JoltWorldFactory.ActiveWorldCount);
            }
            finally
            {
                if (saved) { PlayerPrefs.SetString(preference, original); }
                else { PlayerPrefs.DeleteKey(preference); }
                PlayerPrefs.Save();
                language.Select("zh-CN");
            }
        }

        [UnityTest]
        public IEnumerator InterruptedReplayReleasesItsCapturedStick()
        {
            using var routing = new VirtualInputScope();
            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            yield return Window<SandboxFrontView>();
            var view = Object.FindFirstObjectByType<SandboxFrontView>();
            GameInput game = Object.FindFirstObjectByType<SandboxApplication>().Controls;
            view.single.onClick.Invoke();
            yield return null;
            var stick = (RectTransform)view.stick.transform;
            Vector2 right = RectTransformUtility.WorldToScreenPoint(null,
                stick.TransformPoint(stick.rect.center + Vector2.right * stick.rect.width * .25f));
            var tape = new AiNative.Input.InputRecording
            {
                Start = "Neutral", Configuration = game.Digest, Layout = game.Layout, Width = Screen.width, Height = Screen.height,
                Records = new[]
                {
                    new AiNative.Input.InputRecord { Stage = AiNative.Input.InputStage.Device, Action = "Touchscreen",
                        Contact = 8, Phase = AiNative.Input.ContactPhase.Down, X = right.x, Y = right.y },
                    new AiNative.Input.InputRecord { Stage = AiNative.Input.InputStage.Sample },
                    new AiNative.Input.InputRecord { Stage = AiNative.Input.InputStage.Device, Frame = 1, Time = 30, Action = "Touchscreen",
                        Contact = 8, Phase = AiNative.Input.ContactPhase.Up, X = right.x, Y = right.y }
                }
            };
            using (var replay = new DevicePlayback(tape, game.Digest, game.Layout, releasePointer: game.ReleaseVirtual))
            {
                replay.Advance(game.Devices.SampleTime());
                yield return null;
                Assert.Greater(view.stick.Sample.x, 0);
            }
            yield return null;
            Assert.AreEqual(Vector2Int.zero, view.stick.Sample);
            var keyboard = InputSystem.AddDevice<Keyboard>();
            try
            {
                InputSystem.QueueStateEvent(keyboard, new KeyboardState(Key.A));
                yield return null;
                Assert.Less(view.stick.Sample.x, 0, $"A: focus={Application.isFocused}, down={keyboard.aKey.isPressed}, " +
                    $"enabled={keyboard.enabled}, action={game.Devices.Player.Value(GameActions.Move)}, block={game.Devices.Player.Blocker(GameActions.Move)}");
            }
            finally { InputSystem.RemoveDevice(keyboard); }
            view.arenaLeave.onClick.Invoke();
            view.confirm.onClick.Invoke();
            yield return WaitForMenu(view);
            Assert.AreEqual(0u, JoltWorldFactory.ActiveWorldCount);
        }

        [UnityTest]
        public IEnumerator BindingTrialKeepsUiAndGameplayTogetherAndReverts()
        {
            using var routing = new VirtualInputScope();
            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            yield return Window<SandboxFrontView>();
            GameInput game = Object.FindFirstObjectByType<SandboxApplication>().Controls;
            var keyboard = InputSystem.AddDevice<Keyboard>();
            var module = game.Events.GetComponent<UnityEngine.InputSystem.UI.InputSystemUIInputModule>();
            string original = game.Digest;
            try
            {
                game.ShowHud = true;
                yield return null;
                Assert.True(game.ShowHud);
                game.ShowHud = false;
                var profile = game.Profiles;
                var next = profile.Defaults;
                int move = System.Array.FindIndex(next.Bindings, b => b.BindingId == "move.right");
                int submit = System.Array.FindIndex(next.Bindings, b => b.BindingId == "confirm.key");
                next.Bindings[move].Control = "A";
                Assert.Throws<AiNative.Input.BindingError>(() => profile.Reload(next, true));
                Assert.AreEqual(original, game.Digest);
                next.Bindings[move].Control = "J";
                next.Bindings[submit].Control = "K";
                profile.Reload(next, true);
                using (game.UI.Block("Trial", priority: 1000))
                {
                    game.ApplyEdit(profile);
                    Assert.AreEqual("Trial", game.Devices.Player.Blocker(GameActions.Move));
                    Assert.True(module.submit.action.controls.Contains(keyboard.kKey));
                    Assert.False(module.submit.action.controls.Contains(keyboard.enterKey));
                    Assert.AreNotEqual(original, game.Digest);
                    Assert.AreEqual("Unknown", game.Export().Start);
                }
                yield return null;
                Assert.AreEqual("InactiveArena", game.Devices.Player.Blocker(GameActions.Move));
                var view = Object.FindFirstObjectByType<SandboxFrontView>();
                view.single.onClick.Invoke();
                yield return null;
                Assert.IsNull(game.Devices.Player.Blocker(GameActions.Move));
                game.BeginRecording(2048, 60);
                InputSystem.QueueStateEvent(keyboard, new KeyboardState(Key.J));
                yield return null;
                Assert.True(keyboard.jKey.isPressed, $"J event missing: focus={Application.isFocused}, enabled={keyboard.enabled}");
                Assert.Greater(game.Devices.Player.Value(GameActions.Move).X, 0);
                InputSystem.QueueStateEvent(keyboard, new KeyboardState());
                yield return null;
                Assert.AreEqual("Neutral", game.Export().Start);
                var tape = game.Export();
                Assert.True(game.VerifyActions(tape).Matched);
                game.BeginRecording(2048, 60);
                using (var replay = new DevicePlayback(tape, game.Digest, game.Layout, releasePointer: game.ReleaseVirtual))
                {
                    double deadline = game.Devices.SampleTime() + 5;
                    while (!replay.Finished && game.Devices.SampleTime() < deadline)
                    {
                        replay.Advance(game.Devices.SampleTime());
                        yield return null;
                    }
                    Assert.True(replay.Finished && replay.Result.Matched, replay.Result.Reason);
                    yield return null;
                    yield return null;
                    var comparison = AiNative.Input.InputReplay.Devices(tape, game.Export());
                    Assert.True(comparison.Matched, $"{comparison.Reason} {comparison.Index} {comparison.Actual.Binding}");
                }
                profile = game.Profiles;
                profile.Revert();
                game.ApplyEdit(profile);
                Assert.AreEqual(original, game.Digest);
                Assert.True(module.submit.action.controls.Contains(keyboard.enterKey));
                InputSystem.QueueStateEvent(keyboard, new KeyboardState(Key.J));
                yield return null;
                Assert.AreEqual(0, game.Devices.Player.Value(GameActions.Move).X);
                view.arenaLeave.onClick.Invoke();
                view.confirm.onClick.Invoke();
                yield return WaitForMenu(view);
                Assert.AreEqual(0u, JoltWorldFactory.ActiveWorldCount);
            }
            finally { InputSystem.RemoveDevice(keyboard); }
        }
#endif

        [UnityTest]
        public IEnumerator ZeroStepCommandsKeepRequestAndActualSettlement()
        {
            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            yield return Window<SandboxFrontView>();
            GameInput game = Object.FindFirstObjectByType<SandboxApplication>().Controls;
            using var devices = new AiNative.Unity.Input.DeviceInput(game.Profiles.Effective, GameActions.All, listen: false);
            var history = new AiNative.Input.InputHistory();
            devices.Player.History = history;
            using var match = new LocalArenaMatch(42) { History = () => history };
            for (int i = 1; i <= 3; i++)
            {
                history.Request = i;
                devices.Stick("MoveStick", i == 1 ? Vector2.right : Vector2.left);
                devices.Sample();
                match.Update(i == 3 ? .07 : 0, new Vector2Int(i == 1 ? 100 : -100, 0));
            }
            Assert.Greater(match.State.Tick, 1);
            for (int id = 1; id <= 2; id++)
            {
                var settled = System.Array.FindAll(history.Copy(id), e => e.Stage == AiNative.Input.InputStage.Settled);
                Assert.AreEqual(1, settled.Length);
                Assert.AreEqual(1, settled[0].Tick);
                Assert.AreEqual(id, settled[0].Sequence);
            }
            var tape = new AiNative.Input.InputRecording { Configuration = game.Digest, Start = "Neutral", Records = history.Copy() };
            var comparison = game.VerifyActions(tape);
            Assert.True(comparison.Matched, comparison.Reason + " at " + comparison.Index);
        }

        [UnityTest]
        public IEnumerator ScriptedAgentDrivesMatchAndReleasesOwnership()
        {
            using var routing = new VirtualInputScope();
            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            yield return Window<SandboxFrontView>();
            yield return null;
            GameInput game = Object.FindFirstObjectByType<SandboxApplication>().Controls;
            using var agent = game.EnableAgent();
            string script = Path.Combine(Application.dataPath, "PlayTests", "Scripts", "InputMatch.json");
            agent.Send(File.ReadAllText(script));
            int replies = 0;
            double deadline = Time.realtimeSinceStartupAsDouble + 25;
            while (!agent.Closed && Time.realtimeSinceStartupAsDouble < deadline)
            {
                yield return null;
                while (agent.Receive(out string line))
                {
                    InputReply reply = JsonUtility.FromJson<InputReply>(line);
                    if (!reply.ok)
                    {
                        for (int i = System.Math.Max(0, game.History.Count - 22); i < game.History.Count; i++)
                        {
                            var record = game.History[i];
                            Debug.Log($"{record.Frame} {record.Stage} {record.Phase} {record.Action} {record.Binding} {record.Detail} {record.X} {record.Y}");
                        }
                        Assert.Fail($"{line} frame={Time.frameCount} focus={Application.isFocused} uiFocus={EventSystem.current.isFocused}");
                    }
                    Assert.AreEqual(++replies, reply.id);
                    if (reply.id == 24)
                    {
                        Assert.True(System.Array.Exists(reply.events, e => e.Stage == AiNative.Input.InputStage.Command && e.X < 0));
                        Assert.True(System.Array.Exists(reply.events, e => e.Stage == AiNative.Input.InputStage.Action && e.Action == "move"));
                    }
                }
            }
            Assert.AreEqual(29, replies);
            Assert.True(agent.Closed);
            Assert.AreEqual(0u, JoltWorldFactory.ActiveWorldCount);
            Assert.AreEqual(AiNative.Input.InputSource.Human, game.Devices.Player.Owner(GameActions.Move));
        }

        [UnityTest]
        public IEnumerator TimeoutAndReclaimCancelUnsubmittedMotion()
        {
            using var routing = new VirtualInputScope();
            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            yield return Window<SandboxFrontView>();
            yield return null;
            GameInput game = Object.FindFirstObjectByType<SandboxApplication>().Controls;
            using var agent = game.EnableAgent();
            agent.Send(@"[{""id"":1,""op"":""click"",""target"":""MainMenu.StartButton""},
                {""id"":2,""op"":""set"",""action"":""move"",""value"":[1,0]},
                {""id"":3,""op"":""waitFor"",""condition"":""ExitConfirm.Visible"",""timeoutMs"":80}]");
            double deadline = Time.realtimeSinceStartupAsDouble + 6;
            while (!agent.Closed && Time.realtimeSinceStartupAsDouble < deadline) { yield return null; }
            Assert.AreEqual("Timeout", agent.CloseReason);
            yield return null;
            Assert.AreEqual(AiNative.Input.InputSource.Human, game.Devices.Player.Owner(GameActions.Move));
            Assert.AreEqual(System.Numerics.Vector2.Zero, game.Devices.Player.Value(GameActions.Move));
            using var next = game.EnableAgent();
            next.Send(@"{""id"":4,""op"":""set"",""action"":""move"",""value"":[1,0]}");
            yield return null;
            yield return null;
            Assert.AreEqual(AiNative.Input.InputSource.Test, game.Devices.Player.Owner(GameActions.Move));
            next.Dispose();
            yield return null;
            using var touch = game.EnableAgent();
            touch.Send(@"[{""id"":1,""op"":""touch"",""phase"":""Down"",""target"":""Battle.MoveJoystick"",""pointer"":1,""value"":[0.25,0]},
                {""id"":2,""op"":""waitFor"",""condition"":""ExitConfirm.Visible"",""timeoutMs"":100}]");
            yield return null;
            yield return null;
            Assert.True(game.Condition("Battle.Moving"));
            deadline = Time.realtimeSinceStartupAsDouble + 3;
            while (!touch.Closed && Time.realtimeSinceStartupAsDouble < deadline) { yield return null; }
            Assert.AreEqual("Timeout", touch.CloseReason);
            yield return null;
            Assert.True(game.Condition("Battle.Stopped"));
            Assert.AreEqual(System.Numerics.Vector2.Zero, game.Devices.Player.Value(GameActions.Move));
            Assert.AreEqual(AiNative.Input.InputSource.Human, game.Devices.Player.Owner(GameActions.Move));
        }

        [UnityTest]
        public IEnumerator VirtualDevicesPlayAndRespectExitConfirmation()
        {
            using var routing = new VirtualInputScope();
            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            yield return Window<SandboxFrontView>();
            yield return null;
            var view = Object.FindFirstObjectByType<SandboxFrontView>();
            var front = Object.FindFirstObjectByType<SandboxFrontend>();
            var screen = InputSystem.AddDevice<Touchscreen>();
            var keyboard = InputSystem.AddDevice<Keyboard>();
            Vector2 Center(Component target)
            {
                var rect = (RectTransform)target.transform;
                return RectTransformUtility.WorldToScreenPoint(null, rect.TransformPoint(rect.rect.center));
            }
            void Touch(int id, Vector2 position, Phase phase)
            {
                InputSystem.QueueStateEvent(screen, new TouchState { touchId = id, position = position, phase = phase });
            }
            IEnumerator Tap(Component target)
            {
                Vector2 position = Center(target);
                Touch(2, position, Phase.Began);
                yield return null;
                Touch(2, position, Phase.Ended);
                yield return null;
            }

            try
            {
                yield return Tap(view.single);
                Assert.NotNull(front.Local);
                var stick = (RectTransform)view.stick.transform;
                Vector2 right = RectTransformUtility.WorldToScreenPoint(null,
                    stick.TransformPoint(stick.rect.center + Vector2.right * stick.rect.width * .25f));
                Touch(1, right, Phase.Began);
                yield return null;
                yield return Tap(view.arenaJump);
                Assert.Greater(view.stick.Sample.x, 0);
                double deadline = Time.realtimeSinceStartupAsDouble + 5;
                while (front.Local.Seats[0].NextJumpTick == 0 && Time.realtimeSinceStartupAsDouble < deadline) { yield return null; }
                Assert.Greater(front.Local.Seats[0].NextJumpTick, 0);
                Touch(1, right, Phase.Ended);
                yield return null;
                yield return Tap(view.arenaLeave);
                Assert.True(view.dialog.activeInHierarchy);
                Assert.AreEqual("ExitConfirm", front.Devices.Player.Blocker(GameActions.Jump));
                InputSystem.QueueStateEvent(keyboard, new KeyboardState(Key.Space));
                yield return null;
                Assert.AreEqual(0, front.Devices.Player.Buffer.Pending(GameActions.Jump));
                Assert.AreEqual(Vector2Int.zero, view.stick.Sample);
                yield return Tap(view.cancel);
                Assert.IsNull(front.Devices.Player.Blocker(GameActions.Jump));
                InputSystem.QueueStateEvent(keyboard, new KeyboardState(Key.D));
                yield return null;
                Assert.Greater(view.stick.Sample.x, 0, $"D: focus={Application.isFocused}, down={keyboard.dKey.isPressed}, " +
                    $"enabled={keyboard.enabled}, action={front.Devices.Player.Value(GameActions.Move)}, block={front.Devices.Player.Blocker(GameActions.Move)}");
                InputSystem.QueueStateEvent(keyboard, new KeyboardState());
                yield return null;
                yield return Tap(view.arenaLeave);
                yield return Tap(view.confirm);
                yield return WaitForMenu(view);
                Assert.True(view.menu.activeInHierarchy);
                Assert.AreEqual(0u, JoltWorldFactory.ActiveWorldCount);
            }
            finally
            {
                InputSystem.RemoveDevice(keyboard);
                InputSystem.RemoveDevice(screen);
            }
        }

#if UNITY_EDITOR
        [UnityTest]
        public IEnumerator PendingJumpCannotCrossAnExperimentalBoundary()
        {
            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            var app = Object.FindFirstObjectByType<SandboxApplication>();
            var front = Object.FindFirstObjectByType<SandboxFrontend>();
            yield return new WaitUntil(() => app.State == SandboxLoadState.Ready);
            front.Single();
            var match = front.Local!;
            var trial = match.Trials.Begin();
            match.Trials.Switch(trial.Tick, trial.ConfigHash, trial.WithValue(1));
            front.RequestJump();
            var error = Assert.Throws<AiNative.Hosting.ProtocolException>(() =>
                match.Trials.Switch(trial.Tick, trial.ConfigHash, null));
            Assert.AreEqual("PendingCommands", error!.Code);
            Assert.AreEqual(1, trial.Value);
            Assert.AreEqual(0, match.State.Tick);
        }

        [UnityTest]
        public IEnumerator ExperimentalMatchNeverWritesThePlayerProfile()
        {
            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            var app = Object.FindFirstObjectByType<SandboxApplication>();
            var front = Object.FindFirstObjectByType<SandboxFrontend>();
            yield return new WaitUntil(() => app.State == SandboxLoadState.Ready);
            front.Single();
            var match = front.Local!;
            var image = app.Saves.Current!.Image;
            var trial = match.Trials.Begin();
            match.Trials.Switch(trial.Tick, trial.ConfigHash, trial.WithValue(1));
            var during = front.SaveMatchAsync();
            yield return new WaitUntil(() => during.IsCompleted);
            match.Trials.End();
            var after = front.SaveMatchAsync();
            yield return new WaitUntil(() => after.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Busy, during.Result);
            Assert.AreEqual(AiNative.Save.SaveStatus.Busy, after.Result);
            Assert.AreSame(image, app.Saves.Current.Image);
            front.RequestManualSave();
            Assert.IsFalse(front.WaitingForManual);
            front.LeaveAfterSaving();
            Assert.IsNull(front.Local);
            Assert.AreSame(image, app.Saves.Current.Image);
        }
#endif

        [UnityTest]
        public IEnumerator DetachingDuringLoadCannotPublishTheOldMenu()
        {
            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            var frontend = Object.FindFirstObjectByType<SandboxFrontend>();
            var app = Object.FindFirstObjectByType<SandboxApplication>();
            frontend.enabled = false;
            frontend.enabled = true;
            Assert.AreEqual(SandboxLoadState.Initializing, app.State);
            frontend.Single();
            Assert.IsNull(frontend.Local);
            frontend.enabled = false;
            frontend.enabled = true;
            yield return Window<SandboxFrontView>();
            Assert.AreEqual(SandboxLoadState.Ready, app.State);
            Assert.IsNull(app.StartupError);
            Assert.AreEqual(1, Object.FindObjectsByType<SandboxFrontView>(FindObjectsSortMode.None).Length);
            frontend.enabled = false;
            yield return WaitForIdle(app);
            Assert.AreEqual(SandboxLoadState.Detached, app.State);
            Assert.AreEqual(0, app.Diagnostics.Resources.Count);
        }

#if UNITY_EDITOR
        [UnityTest]
        public IEnumerator DetachWhileProfileIsOpeningDoesNotPublishTheOldMenu()
        {
            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            yield return Window<SandboxFrontView>();
            var frontend = Object.FindFirstObjectByType<SandboxFrontend>();
            var app = Object.FindFirstObjectByType<SandboxApplication>();
            frontend.enabled = false;
            yield return WaitForIdle(app);
            // 独立目录，利用存储的发布检查点把实际开档固定在后台写入阶段。
            string folder = Path.Combine(Application.temporaryCachePath, System.Guid.NewGuid().ToString("N"));
            var field = typeof(AiNative.UnityCore.Save.SaveService).GetField("_store",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var original = field.GetValue(app.Saves);
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            bool block = false;
            field.SetValue(app.Saves, new AiNative.Save.Storage.FileSaveStore(folder, stage =>
            {
                if (!block || stage != AiNative.Save.Storage.PublishStage.BeforePublish) { return; }
                entered.Set();
                if (!release.Wait(System.TimeSpan.FromSeconds(15))) { throw new System.TimeoutException(); }
            }));
            try
            {
                var other = app.Saves.OpenAsync("other", SandboxFrontend.SaveModules);
                yield return new WaitUntil(() => other.IsCompleted);
                Assert.AreEqual(AiNative.Save.SaveStatus.Success, other.Result);
                block = true;
                frontend.enabled = true;
                double timeout = Time.realtimeSinceStartupAsDouble + 10;
                while (!entered.IsSet && Time.realtimeSinceStartupAsDouble < timeout) { yield return null; }
                Assert.True(entered.IsSet);
                Assert.AreEqual(SandboxLoadState.Initializing, app.State);
                frontend.enabled = false;
                release.Set();
                yield return WaitForIdle(app);
                Assert.AreEqual(SandboxLoadState.Detached, app.State);
                Assert.IsNull(app.StartupError);
                Assert.IsNull(Object.FindFirstObjectByType<SandboxFrontView>());
                Assert.Zero(app.Diagnostics.Resources.Count);
                block = false;
                var switchAway = app.Saves.OpenAsync("other", SandboxFrontend.SaveModules);
                yield return new WaitUntil(() => switchAway.IsCompleted);
                Assert.AreEqual(AiNative.Save.SaveStatus.Success, switchAway.Result);
            }
            finally
            {
                release.Set();
                field.SetValue(app.Saves, original);
            }
            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            yield return Window<SandboxFrontView>();
            Assert.AreEqual(1, Object.FindObjectsByType<SandboxFrontView>(FindObjectsSortMode.None).Length);
            Directory.Delete(folder, true);
        }

        [UnityTest]
        public IEnumerator MissingSphereReleasesBoxAndRetryReloadsRepairedCatalog()
        {
            var catalog = Path.GetFullPath(Path.Combine(Application.streamingAssetsPath, "AiNativeAssets", "catalog.json"));
            if (System.Environment.GetEnvironmentVariable("AINATIVE_ISOLATED_CATALOG") != catalog)
            { Assert.Ignore("Run scripts/unity_physics.py verify to inject a fault in an isolated copy."); }

            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            yield return Window<SandboxFrontView>();
            var frontend = Object.FindFirstObjectByType<SandboxFrontend>();
            var app = Object.FindFirstObjectByType<SandboxApplication>();
            frontend.enabled = false;
            yield return WaitForIdle(app);
            yield return AiNative.UnityCore.Core.Inst.CloseAsync().ToCoroutine();

            var original = File.ReadAllBytes(catalog);
            const string address = "Assets/Presentation/Sphere";
            string text = File.ReadAllText(catalog);
            StringAssert.Contains(address, text);
            try
            {
                // 只替换目录里的地址。保留原包，让 Box 先加载成功。
                File.WriteAllText(catalog, text.Replace("\"" + address + "\"", "\"Assets/Presentation/MissingSphere\""));
                LogAssert.Expect(LogType.Exception, new Regex("Unknown address"));
                frontend.enabled = true;
                yield return WaitForIdle(app);
                Assert.AreEqual(SandboxLoadState.Failed, app.State);
                var error = (AssetException)app.StartupError;
                Assert.AreEqual("AddressNotFound", error.Code);
                Assert.AreEqual(address, error.Address);
                Assert.AreEqual(0, app.Diagnostics.Resources.Count);
            }
            finally { File.WriteAllBytes(catalog, original); }
            app.Retry();
            yield return WaitForIdle(app);
            Assert.AreEqual(SandboxLoadState.Ready, app.State);
            Assert.IsNull(app.StartupError);
            Assert.IsNotNull(Object.FindFirstObjectByType<SandboxFrontView>());
        }
#endif

        // 只让本次启动失败。Core 保留已注册的实例，重启后不再影响后续场景。
        private sealed class FailOnce : IModule
        {
            private bool _failed;
            public string GetModuleName() => "Sandbox startup test";
            public void OnRegister(ICore core) { }
            public UniTask<UniCoreException> Initialize(ICore core, CancellationToken token)
            {
                if (_failed) { return UniTask.FromResult<UniCoreException>(null); }
                _failed = true;
                throw new System.InvalidOperationException("Injected Sandbox startup failure");
            }
            public void AfterInitialize(ICore core) { }
            public UniTask<UniCoreException> Start(ICore core, CancellationToken token) =>
                UniTask.FromResult<UniCoreException>(null);
            public void AfterStart(ICore core) { }
            public void Shut(ICore core) { }
        }

        [UnityTest]
        public IEnumerator FailedCoreStartupCanRetryWithoutReloadingTheScene()
        {
            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            yield return Window<SandboxFrontView>();
            var frontend = Object.FindFirstObjectByType<SandboxFrontend>();
            var app = Object.FindFirstObjectByType<SandboxApplication>();
            frontend.enabled = false;
            yield return WaitForIdle(app);
            var core = AiNative.UnityCore.Core.Inst;
            yield return core.CloseAsync().ToCoroutine();
            core.RegisterModule(new FailOnce());

            LogAssert.Expect(LogType.Exception, new Regex("Injected Sandbox startup failure"));
            frontend.enabled = true;
            yield return WaitForIdle(app);
            Assert.AreEqual(AiNative.UnityCore.CoreState.Faulted, core.State);
            Assert.AreEqual(SandboxLoadState.Failed, app.State);
            Assert.IsNotNull(app.GetComponent<SandboxStartupError>());
            Assert.IsFalse(app.Language.BusinessReady);
            Assert.IsTrue(app.Language.Contains(TextKeys.Retry));
            string original = app.Language.Current;
            foreach (string code in new[] { "zh-CN", "en" })
            {
                app.Language.Select(code);
                yield return new WaitForEndOfFrame();
                var image = ScreenCapture.CaptureScreenshotAsTexture();
                try
                {
                    string output = System.Environment.GetEnvironmentVariable("AINATIVE_PHYSICS_EVIDENCE");
                    if (!string.IsNullOrEmpty(output))
                    { File.WriteAllBytes(Path.Combine(output, "startup-" + code + ".png"), image.EncodeToPNG()); }
                    int Bright(int y, int height) => image.GetPixels(0, y, image.width, height)
                        .Count(p => p.r > .75f && p.g > .75f && p.b > .75f);
                    Assert.Greater(Bright(image.height / 2 - 35, 130), 35, "No message pixels");
                    Assert.Greater(Bright(image.height / 2 - 109, 40), 35, "No retry pixels");
                }
                finally { Object.Destroy(image); }
            }
            app.Language.Select(original);
            app.Retry();
            yield return WaitForIdle(app);
            yield return null;
            Assert.IsNull(app.GetComponent<SandboxStartupError>());
            Assert.AreEqual(SandboxLoadState.Ready, app.State);
            Assert.IsNull(app.StartupError);
            Assert.IsTrue(core.IsRunning);
            Assert.IsNotNull(Object.FindFirstObjectByType<SandboxFrontView>());
        }

        [UnityTest]
        public IEnumerator MenuFailureReleasesResourcesAndNextAttachRecovers()
        {
            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            yield return Window<SandboxFrontView>();
            var frontend = Object.FindFirstObjectByType<SandboxFrontend>();
            var app = Object.FindFirstObjectByType<SandboxApplication>();
            frontend.enabled = false;
            yield return WaitForIdle(app);

            // 在启动请求加载球体前占用同一个页面，让真实 UI 模块拒绝第二次 Push。
            LogAssert.Expect(LogType.Exception, new Regex("Cannot open ball match menu: AlreadyOpen"));
            frontend.enabled = true;
            var ui = AiNative.UnityCore.Core.Inst.GetModule<IUI>();
            var open = ui.PushAsync<SandboxFrontView>().AsTask();
            yield return WaitForIdle(app);
            Assert.True(open.IsCompleted && open.Result.Succeeded);
            Assert.AreEqual(SandboxLoadState.Failed, app.State);
            StringAssert.Contains("AlreadyOpen", app.StartupError.Message);
            Assert.AreEqual(0, app.Diagnostics.Resources.Count);
            Assert.IsNull(Object.FindFirstObjectByType<SandboxFrontView>());
            frontend.Single();
            frontend.Online();
            Assert.IsNull(frontend.Local);
            Assert.False(frontend.OnlineMode);

            app.Retry();
            yield return Window<SandboxFrontView>();
            Assert.AreEqual(SandboxLoadState.Ready, app.State);
            Assert.IsNull(app.StartupError);
        }

        private static IEnumerator WaitForIdle(SandboxApplication app)
        {
            double deadline = Time.realtimeSinceStartupAsDouble + 30;
            while (!app.Idle && Time.realtimeSinceStartupAsDouble < deadline) { yield return null; }
            Assert.True(app.Idle, "Sandbox startup or cleanup is still pending.");
        }

        [UnityTest]
        public IEnumerator MatchStickSamplesKeyboardAndTouchAndReleasesOnlyItsOwnPointer()
        {
            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            yield return Window<SandboxFrontView>();
            var page = Object.FindFirstObjectByType<SandboxFrontView>();
            page.arena.SetActive(true);
            Canvas.ForceUpdateCanvases();
            var stick = page.stick;
            Assert.AreEqual(new Vector2Int(70, 70), stick.Poll(Vector2.one));
            var rect = (RectTransform)stick.transform;
            var half = rect.rect.center + Vector2.up * (rect.rect.width - stick.knob.rect.width) * .25f;
            var touch = new PointerEventData(EventSystem.current)
                { pointerId = 4, position = RectTransformUtility.WorldToScreenPoint(null, rect.TransformPoint(half)) };
            stick.OnPointerDown(touch);
            var sample = stick.Poll(Vector2.right);
            Assert.AreEqual(0, sample.x);
            Assert.That(sample.y, Is.InRange(49, 50));
            stick.ReleaseDevice(100);
            Assert.AreEqual(sample, stick.Poll(Vector2.zero));
            stick.OnPointerUp(new PointerEventData(EventSystem.current) { pointerId = 5 });
            Assert.AreEqual(sample, stick.Poll(Vector2.zero));
            stick.SendMessage("OnApplicationFocus", false);
            Assert.AreEqual(Vector2Int.zero, stick.Poll(Vector2.up));
            stick.OnPointerDown(touch);
            Assert.AreEqual(sample, stick.Poll(Vector2.zero));
            stick.OnPointerUp(touch);
            Assert.AreEqual(Vector2Int.zero, stick.Poll(Vector2.zero));
            Assert.AreEqual(Vector2.zero, stick.knob.anchoredPosition);
            page.arena.SetActive(false);
        }

        [UnityTest]
        public IEnumerator MenuAndLobbyAllocateNoLocalWorldAndSinglePlayerReleasesItOnReturn()
        {
            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            yield return Window<SandboxFrontView>();
            var view = Object.FindFirstObjectByType<SandboxFrontView>();
            Object.FindFirstObjectByType<SandboxApplication>().Language.Select("zh-CN");
            Assert.True(view.menu.activeInHierarchy);
            Assert.AreEqual(0u, JoltWorldFactory.ActiveWorldCount);
            void AssertPanelVisible(GameObject panel)
            {
                Canvas.ForceUpdateCanvases();
                var corners = new Vector3[4];
                ((RectTransform)panel.transform).GetWorldCorners(corners);
                foreach (var corner in corners)
                {
                    Vector2 point = RectTransformUtility.WorldToScreenPoint(null, corner);
                    string location = $"{panel.name} corner at {point} on {Screen.width}×{Screen.height}";
                    Assert.That(point.x, Is.InRange(-.5f, Screen.width + .5f), location);
                    Assert.That(point.y, Is.InRange(-.5f, Screen.height + .5f), location);
                }
            }
            AssertPanelVisible(view.menu);
            view.online.onClick.Invoke();
            Assert.True(view.lobby.activeInHierarchy);
#if UNITY_EDITOR
            Assert.IsNull(Object.FindFirstObjectByType<SandboxFrontend>().TrialControls);
#endif
            Assert.False(view.create.IsInteractable());
            yield return null;
            AssertPanelVisible(view.lobby);
            void Drag(UnityEngine.UI.Slider slider)
            {
                var track = (RectTransform)slider.handleRect.parent;
                var pointer = new PointerEventData(EventSystem.current) { button = PointerEventData.InputButton.Left };
                Vector2 ScreenPoint(float fraction) => RectTransformUtility.WorldToScreenPoint(null,
                    track.TransformPoint(new Vector3(Mathf.Lerp(track.rect.xMin, track.rect.xMax, fraction), track.rect.center.y)));
                pointer.position = ScreenPoint(.3f);
                var hits = new List<RaycastResult>();
                EventSystem.current.RaycastAll(pointer, hits);
                Assert.That(hits, Is.Not.Empty, $"Slider at {pointer.position} on {Screen.width}×{Screen.height}");
                Assert.AreSame(slider.gameObject, ExecuteEvents.GetEventHandler<IDragHandler>(hits[0].gameObject));
                slider.OnPointerDown(pointer);
                pointer.position = ScreenPoint(.7f);
                slider.OnDrag(pointer);
                slider.OnPointerUp(pointer);
            }
            Drag(view.lobbyDelay);
            Assert.AreEqual(0, view.arenaDownlink.value);
            Drag(view.lobbyDownlink);
            Assert.AreEqual("模拟下行 +350 ms", view.lobbyDownlinkLabel.text);
            Assert.AreEqual(35, view.arenaDownlink.value);
            Assert.AreEqual("模拟上行 +350 ms", view.lobbyDelayLabel.text);
            Assert.AreEqual(35, view.arenaDelay.value);
            Assert.AreEqual(0, view.lobbyJitter.value);
            Drag(view.lobbyJitter);
            Assert.AreEqual("延迟波动 ±70 ms", view.lobbyJitterLabel.text);
            Assert.AreEqual(7, view.arenaJitter.value);
            Assert.AreEqual(0u, JoltWorldFactory.ActiveWorldCount);
            view.back.onClick.Invoke();
            Assert.True(view.menu.activeInHierarchy);
            view.single.onClick.Invoke();
            var front = Object.FindFirstObjectByType<SandboxFrontend>();
            Assert.True(view.arena.activeInHierarchy);
            Assert.False(front.OnlineMode);
            Assert.False(view.arenaFrames.gameObject.activeInHierarchy);
            Assert.AreEqual(4, front.Local.Seats.Count);
            Assert.AreEqual(1u, JoltWorldFactory.ActiveWorldCount);
            foreach (var seat in front.Local.Seats) { Assert.AreEqual(5, seat.Lives); }
#if UNITY_EDITOR
            var controls = front.TrialControls;
            var trial = controls.Begin();
            ulong id = front.Local.Seats[0].BodyId;
            var originalPosition = front.ArenaBody(id).position;
            controls.Switch(0, trial.ConfigHash, trial.WithValue(1));
#endif
            view.arenaJump.onClick.Invoke();
            double deadline = Time.realtimeSinceStartupAsDouble + 30;
            while (front.Local.State.Tick < 3 && Time.realtimeSinceStartupAsDouble < deadline) { yield return null; }
            Assert.Greater(front.Local.Seats[0].NextJumpTick, front.Local.State.Tick);
#if UNITY_EDITOR
            Assert.False(view.arenaJump.interactable);
            Assert.AreNotEqual(originalPosition, front.ArenaBody(id).position);
            controls.Switch(trial.Tick, trial.ConfigHash, null);
            Assert.AreEqual(0, front.Local.State.Tick);
            Assert.AreEqual(originalPosition, front.ArenaBody(id).position);
            Assert.True(view.arenaJump.interactable);
            Assert.AreEqual(1u, JoltWorldFactory.ActiveWorldCount);
#endif
            view.arenaLeave.onClick.Invoke();
            view.cancel.onClick.Invoke();
            Assert.True(view.arena.activeInHierarchy);
            view.arenaLeave.onClick.Invoke();
            view.confirm.onClick.Invoke();
            yield return WaitForMenu(view);
            Assert.AreEqual(0u, JoltWorldFactory.ActiveWorldCount);
            Assert.True(view.menu.activeInHierarchy);
            Object.FindFirstObjectByType<SandboxFrontend>().enabled = false;
            var app = Object.FindFirstObjectByType<SandboxApplication>();
            while (!app.Idle && Time.realtimeSinceStartupAsDouble < deadline) { yield return null; }
            Assert.True(app.Idle);
            Assert.AreEqual(SandboxLoadState.Detached, app.State);
            var released = app.Diagnostics;
            Assert.AreEqual(0, released.Bundles.Count);
            Assert.AreEqual(0, released.Resources.Count);
            Assert.AreEqual(0, released.PendingOperations);
            Assert.AreEqual(0, released.Errors.Count);
        }

        private static IEnumerator WaitForMenu(SandboxFrontView view)
        {
            double deadline = Time.realtimeSinceStartupAsDouble + 20;
            while (!view.menu.activeInHierarchy && Time.realtimeSinceStartupAsDouble < deadline) { yield return null; }
            Assert.IsTrue(view.menu.activeInHierarchy, view.question.text);
        }

#if UNITY_EDITOR
        [UnityTest]
        public IEnumerator RetryOpeningWaitsForTheLeaseAndKeepsTheSameCommit()
        {
            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            yield return Window<SandboxFrontView>();
            var app = Object.FindFirstObjectByType<SandboxApplication>();
            var front = Object.FindFirstObjectByType<SandboxFrontend>();
            var baseline = app.Saves.Current.Image.CommitId;
            front.enabled = false;
            yield return WaitForIdle(app);
            yield return AiNative.UnityCore.Core.Inst.CloseAsync().ToCoroutine();
            string lease = Path.Combine(Application.persistentDataPath, "saves-dev",
                SandboxApplication.StoreName(), "profile-default", "lease");
            SandboxFrontView view;
            using (new FileStream(lease, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                front.enabled = true;
                yield return WaitForIdle(app);
                Assert.AreEqual(SandboxLoadState.Ready, app.State);
                view = Object.FindFirstObjectByType<SandboxFrontView>();
                Assert.IsNull(app.Saves.Current);
                Assert.IsTrue(view.RetryOpen.gameObject.activeInHierarchy);
                yield return ArenaSmokeUi.Click(view.RetryOpen).ToCoroutine();
                yield return new WaitUntil(() => !front.Loading);
                Assert.IsNull(app.Saves.Current);
                Assert.IsTrue(view.RetryOpen.interactable);
                Assert.IsTrue(view.online.interactable);
            }
            yield return ArenaSmokeUi.Click(view.RetryOpen).ToCoroutine();
            yield return new WaitUntil(() => !front.Loading);
            Assert.AreEqual(baseline, app.Saves.Current.Image.CommitId);
            Assert.IsFalse(view.RetryOpen.gameObject.activeSelf);
            Assert.IsTrue(view.Resume.gameObject.activeSelf);
            Assert.AreEqual(0u, JoltWorldFactory.ActiveWorldCount);
        }

        [UnityTest]
        public IEnumerator WaitingManualSaveCannotBeReplacedByLeave()
        {
            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            yield return Window<SandboxFrontView>();
            var view = Object.FindFirstObjectByType<SandboxFrontView>();
            var front = Object.FindFirstObjectByType<SandboxFrontend>();
            var profile = Object.FindFirstObjectByType<SandboxApplication>().Saves.Current;
            view.single.onClick.Invoke();
            var baseline = profile.Image.CommitId;
            view.arenaJump.onClick.Invoke();
            view.Save.onClick.Invoke();
            Assert.IsTrue(front.WaitingForManual);
            Assert.IsFalse(view.arenaLeave.interactable);
            view.arenaLeave.onClick.Invoke();
            front.LeaveAfterSaving();
            Assert.IsFalse(front.ExitPending);
            Assert.IsFalse(view.dialog.activeInHierarchy);
            double deadline = Time.realtimeSinceStartupAsDouble + 20;
            while (front.SaveBusy && Time.realtimeSinceStartupAsDouble < deadline) { yield return null; }
            Assert.IsFalse(front.SaveBusy);
            Assert.AreNotEqual(baseline, profile.Image.CommitId);
            Assert.AreEqual("match", profile.ContinuePoint.Id);
            Assert.IsTrue(front.PublishedTick.HasValue);
            Assert.IsTrue(view.arenaLeave.interactable);
            view.arenaLeave.onClick.Invoke();
            view.confirm.onClick.Invoke();
            yield return WaitForMenu(view);
            CollectionAssert.IsEmpty(profile.DirtyKeys);
            Assert.AreEqual(0u, JoltWorldFactory.ActiveWorldCount);
        }

        [UnityTest]
        public IEnumerator RealMenuSavesContinuesAndRestartsFromKickoff()
        {
            yield return SceneManager.LoadSceneAsync("PhysicsSandbox");
            yield return Window<SandboxFrontView>();
            var view = Object.FindFirstObjectByType<SandboxFrontView>();
            var front = Object.FindFirstObjectByType<SandboxFrontend>();
            yield return ArenaSmokeUi.Click(view.single).ToCoroutine();
            ulong seed = front.Local.Seed;
            yield return ArenaSmokeUi.Click(view.arenaJump).ToCoroutine();
            yield return new WaitUntil(() => front.Local.State.Tick > 3 && front.Local.CanCapture);
            float scale = Time.timeScale;
            try
            {
                Time.timeScale = 0;
                long tick = front.Local.State.Tick;
                yield return ArenaSmokeUi.Click(view.Save).ToCoroutine();
                yield return new WaitUntil(() => !front.SaveBusy);
                Assert.AreEqual(tick, front.PublishedTick);
                Assert.AreEqual(tick, front.Local.State.Tick);
                yield return ArenaSmokeUi.Click(view.arenaLeave).ToCoroutine();
                yield return ArenaSmokeUi.Click(view.confirm).ToCoroutine();
                yield return WaitForMenu(view);
                Assert.AreEqual(0u, JoltWorldFactory.ActiveWorldCount);
                yield return ArenaSmokeUi.Click(view.Resume).ToCoroutine();
                yield return new WaitUntil(() => !front.Loading);
                Assert.AreEqual(tick, front.Local.State.Tick);
                Assert.AreEqual(seed, front.Local.Seed);
                Assert.AreEqual(1u, JoltWorldFactory.ActiveWorldCount);
                Time.timeScale = 1;
                yield return new WaitUntil(() => front.Local.State.Tick > tick);
                yield return ArenaSmokeUi.Click(view.arenaLeave).ToCoroutine();
                yield return ArenaSmokeUi.Click(view.confirm).ToCoroutine();
                yield return WaitForMenu(view);
                Assert.AreEqual(0u, JoltWorldFactory.ActiveWorldCount);
                Time.timeScale = 0;
                yield return ArenaSmokeUi.Click(view.Kickoff).ToCoroutine();
                Assert.IsTrue(view.dialog.activeInHierarchy);
                yield return ArenaSmokeUi.Click(view.confirm).ToCoroutine();
                yield return new WaitUntil(() => !front.Loading);
                Assert.AreEqual(seed, front.Local.Seed);
                Assert.AreEqual(0, front.Local.State.Tick);
                yield return ArenaSmokeUi.Click(view.arenaLeave).ToCoroutine();
                yield return ArenaSmokeUi.Click(view.confirm).ToCoroutine();
                yield return WaitForMenu(view);
                Assert.AreEqual(0u, JoltWorldFactory.ActiveWorldCount);
            }
            finally { Time.timeScale = scale; }
        }
#endif

        private static IEnumerator Window<T>() where T : MonoBehaviour
        {
            double deadline = Time.realtimeSinceStartupAsDouble + 30;
            while (Object.FindFirstObjectByType<T>() == null && Time.realtimeSinceStartupAsDouble < deadline)
            { yield return null; }
            Assert.NotNull(Object.FindFirstObjectByType<T>());
        }
    }
}
