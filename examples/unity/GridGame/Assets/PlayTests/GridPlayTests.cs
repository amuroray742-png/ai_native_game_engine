#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using AiNative.Core;
using AiNative.Examples.GridGame.Play;
using AiNative.GridGame;
using AiNative.Hosting;
using AiNative.Unity;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace AiNative.Examples.GridGame.PlayTests
{
    public sealed class GridPlayTests
    {
        private GridGameBootstrap _game = null!;
        private string _output = "";
        private string _inputs = "";

#if UNITY_EDITOR
        [UnityTest]
        public IEnumerator TrialCannotOverwriteTurnAfterRecordingStops()
        {
            var store = new AiNative.Save.MemorySaveStore();
            var open = AiNative.Save.ProfileSession.CreateProfileAsync(store,
                new AiNative.Save.SaveRegistry(GridUiApplication.Turn), "trial");
            yield return new WaitUntil(() => open.IsCompleted);
            var player = open.Result.Session!;
            var image = player.Image;
            var controls = _game.TrialControls!;
            var trial = controls.Begin();
            controls.Switch(trial.Tick, trial.ConfigHash, trial.WithValue(3));
            var during = _game.SaveTurnAsync(player, "story", "trial");
            yield return new WaitUntil(() => during.IsCompleted);
            controls.Verify(trial.Export());
            controls.End();
            var after = _game.SaveTurnAsync(player, "story", "trial");
            yield return new WaitUntil(() => after.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Busy, during.Result);
            Assert.AreEqual(AiNative.Save.SaveStatus.Busy, after.Result);
            Assert.AreSame(image, player.Image);
            _game.Restart();
            var regular = _game.SaveTurnAsync(player, "story", "regular");
            yield return new WaitUntil(() => regular.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, regular.Result);
        }
#endif

        private sealed class LostReceipt : AiNative.Save.ISaveStore
        {
            private readonly AiNative.Save.MemorySaveStore _store = new();
            internal bool LoseNextReceipt;
            internal bool Offline;
            internal bool ThrowOnPublish;
            internal int Writes;
            internal Guid LastId;

            public AiNative.Save.SaveResult Read(string id) => Offline
                ? new AiNative.Save.SaveResult(AiNative.Save.SaveStatus.Unavailable)
                : _store.Read(id);

            public AiNative.Save.SaveResult Publish(AiNative.Save.ProfileImage candidate,
                AiNative.Save.Durability durability, System.Threading.CancellationToken cancellation)
            {
                Writes++;
                LastId = candidate.CommitId;
                var result = _store.Publish(candidate, durability, cancellation);
                // The new freshness check must reach storage before the publication loses its receipt.
                if (LoseNextReceipt && result.Succeeded) { LoseNextReceipt = false; Offline = true; }
                if (ThrowOnPublish && result.Succeeded) { throw new IOException("Lost publication receipt"); }
                return Offline && result.Succeeded
                    ? new AiNative.Save.SaveResult(AiNative.Save.SaveStatus.OutcomeUnknown, LastId) : result;
            }
        }

        [UnityTest]
        public IEnumerator UnknownContinuationIsConfirmedWithoutReinstalling()
        {
            var store = new LostReceipt();
            var open = AiNative.Save.ProfileSession.CreateProfileAsync(store,
                new AiNative.Save.SaveRegistry(GridUiApplication.Turn), "receipt");
            yield return new WaitUntil(() => open.IsCompleted);
            var player = open.Result.Session!;
            var save = _game.SaveTurnAsync(player, "story", "one");
            yield return new WaitUntil(() => save.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, save.Result);
            store.LoseNextReceipt = true;
            var previous = _game.Session;
            var load = _game.LoadTurnAsync(player, "story", "one");
            yield return new WaitUntil(() => load.IsCompleted);
            Assert.AreNotSame(previous, _game.Session);
            Assert.AreEqual(store.LastId, player.UnresolvedCommit);
            Assert.IsTrue(load.Result.Installed);
            Assert.AreEqual(AiNative.Save.SaveStatus.OutcomeUnknown, load.Result.ContinueStatus);
            Assert.AreEqual(store.LastId, load.Result.UnconfirmedCommit);
            int writes = store.Writes;
            var installed = _game.Session;
            var unresolved = load.Result.RetryContinueAsync();
            yield return new WaitUntil(() => unresolved.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.OutcomeUnknown, unresolved.Result);
            store.Offline = false;
            var confirm = load.Result.RetryContinueAsync();
            yield return new WaitUntil(() => confirm.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, confirm.Result);
            Assert.AreEqual(store.LastId, player.Image.CommitId);
            Assert.IsNull(load.Result.UnconfirmedCommit);
            Assert.AreEqual(writes, store.Writes);
            Assert.AreSame(installed, _game.Session);
        }

        [UnityTest]
        public IEnumerator LeavingTurnStillAllowsConfirmationOfTheOriginalCommit()
        {
            var store = new LostReceipt();
            var open = AiNative.Save.ProfileSession.CreateProfileAsync(store,
                new AiNative.Save.SaveRegistry(GridUiApplication.Turn), "departure");
            yield return new WaitUntil(() => open.IsCompleted);
            var player = open.Result.Session!;
            var save = _game.SaveTurnAsync(player, "story", "one");
            yield return new WaitUntil(() => save.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, save.Result);
            store.LoseNextReceipt = true;
            var load = _game.LoadTurnAsync(player, "story", "one");
            yield return new WaitUntil(() => load.IsCompleted);
            Assert.AreEqual(store.LastId, load.Result.UnconfirmedCommit);
            int writes = store.Writes;
            yield return SceneManager.LoadSceneAsync("GridGame");
            Assert.IsTrue(_game == null);
            store.Offline = false;
            var resolve = load.Result.RetryContinueAsync();
            yield return new WaitUntil(() => resolve.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, resolve.Result);
            Assert.IsNull(player.UnresolvedCommit);
            Assert.AreEqual(writes, store.Writes);
        }

        [UnityTest]
        public IEnumerator PublishedTurnWithThrowingStoreStillReturnsAnInstalledMatch()
        {
            var store = new LostReceipt();
            var open = AiNative.Save.ProfileSession.CreateProfileAsync(store,
                new AiNative.Save.SaveRegistry(GridUiApplication.Turn), "exception");
            yield return new WaitUntil(() => open.IsCompleted);
            var player = open.Result.Session!;
            var save = _game.SaveTurnAsync(player, "story", "one");
            yield return new WaitUntil(() => save.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, save.Result);
            store.ThrowOnPublish = true;
            var load = _game.LoadTurnAsync(player, "story", "one");
            yield return new WaitUntil(() => load.IsCompleted);
            Assert.IsTrue(load.Result.Installed);
            Assert.AreEqual(store.LastId, load.Result.UnconfirmedCommit);
            Assert.IsInstanceOf<IOException>(load.Result.ContinueError);
            int writes = store.Writes;
            var resolve = load.Result.RetryContinueAsync();
            yield return new WaitUntil(() => resolve.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, resolve.Result);
            Assert.AreEqual(writes, store.Writes);
        }

        [UnityTest]
        public IEnumerator RetryingContinuationCannotRaceAnotherTurn()
        {
            var store = new AiNative.Save.MemorySaveStore();
            var open = AiNative.Save.ProfileSession.CreateProfileAsync(store,
                new AiNative.Save.SaveRegistry(GridUiApplication.Turn), "retry");
            yield return new WaitUntil(() => open.IsCompleted);
            var player = open.Result.Session!;
            foreach (var point in new[] { "one", "two" })
            {
                var save = _game.SaveTurnAsync(player, "story", point);
                yield return new WaitUntil(() => save.IsCompleted);
                Assert.AreEqual(AiNative.Save.SaveStatus.Success, save.Result);
            }
            store.BeforePublish = _ => AiNative.Save.SaveStatus.Unavailable;
            var load = _game.LoadTurnAsync(player, "story", "one");
            yield return new WaitUntil(() => load.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Unavailable, load.Result.ContinueStatus);
            using var entered = new System.Threading.ManualResetEventSlim();
            using var release = new System.Threading.ManualResetEventSlim();
            store.BeforePublish = _ =>
            {
                entered.Set();
                return release.Wait(TimeSpan.FromSeconds(10)) ? AiNative.Save.SaveStatus.Success : AiNative.Save.SaveStatus.Unavailable;
            };
            var retry = load.Result.RetryContinueAsync();
            try
            {
                yield return new WaitUntil(() => entered.IsSet || retry.IsCompleted);
                Assert.IsTrue(entered.IsSet);
                var other = _game.LoadTurnAsync(player, "story", "two");
                Assert.IsTrue(other.IsCompleted, "A retry owns the same turn as the initial write.");
                Assert.AreEqual(AiNative.Save.SaveStatus.Busy, other.Result.LoadStatus);
            }
            finally { release.Set(); }
            yield return new WaitUntil(() => retry.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, retry.Result);
        }

        [UnityTest]
        public IEnumerator LoadingIsExclusiveUntilTheFirstContinuationCompletes()
        {
            var store = new AiNative.Save.MemorySaveStore();
            var open = AiNative.Save.ProfileSession.CreateProfileAsync(store,
                new AiNative.Save.SaveRegistry(GridUiApplication.Turn), "exclusive");
            yield return new WaitUntil(() => open.IsCompleted);
            var player = open.Result.Session!;
            var save = _game.SaveTurnAsync(player, "story", "one");
            yield return new WaitUntil(() => save.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, save.Result);
            using var entered = new System.Threading.ManualResetEventSlim();
            using var release = new System.Threading.ManualResetEventSlim();
            store.BeforePublish = _ =>
            {
                entered.Set();
                return release.Wait(TimeSpan.FromSeconds(10)) ? AiNative.Save.SaveStatus.Success : AiNative.Save.SaveStatus.Unavailable;
            };
            var first = _game.LoadTurnAsync(player, "story", "one");
            try
            {
                yield return new WaitUntil(() => entered.IsSet || first.IsCompleted);
                Assert.IsTrue(entered.IsSet);
                var other = _game.LoadTurnAsync(player, "story", "one");
                Assert.IsTrue(other.IsCompleted, "The second operation must not begin installing another turn.");
                Assert.AreEqual(AiNative.Save.SaveStatus.Busy, other.Result.LoadStatus);
            }
            finally { release.Set(); }
            yield return new WaitUntil(() => first.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, first.Result.ContinueStatus);
        }

        [UnityTest]
        public IEnumerator InstalledTurnSurvivesFailedContinuation()
        {
            var store = new AiNative.Save.MemorySaveStore();
            var open = AiNative.Save.ProfileSession.CreateProfileAsync(store,
                new AiNative.Save.SaveRegistry(GridUiApplication.Turn), "resume");
            yield return new WaitUntil(() => open.IsCompleted);
            var player = open.Result.Session!;
            var save = _game.SaveTurnAsync(player, "story", "one");
            yield return new WaitUntil(() => save.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, save.Result);
            var previous = _game.Session;
            store.BeforePublish = _ => AiNative.Save.SaveStatus.Unavailable;
            var load = _game.LoadTurnAsync(player, "story", "one");
            yield return new WaitUntil(() => load.IsCompleted);
            Assert.AreNotSame(previous, _game.Session);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, load.Result.LoadStatus);
            Assert.AreEqual(AiNative.Save.SaveStatus.Unavailable, load.Result.ContinueStatus);
            var installed = _game.Session;
            long revision = player.Image.Revision;
            store.BeforePublish = null;
            var retry = load.Result.RetryContinueAsync();
            yield return new WaitUntil(() => retry.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, retry.Result);
            var again = load.Result.RetryContinueAsync();
            yield return new WaitUntil(() => again.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, again.Result);
            Assert.AreEqual(revision + 1, player.Image.Revision);
            Assert.AreSame(installed, _game.Session);
        }

        [UnityTest]
        public IEnumerator RestartConfirmsPendingPositionBeforeReplacingTheBoard()
        {
            var store = new AiNative.Save.MemorySaveStore();
            var open = AiNative.Save.ProfileSession.CreateProfileAsync(store,
                new AiNative.Save.SaveRegistry(GridUiApplication.Turn), "restart");
            yield return new WaitUntil(() => open.IsCompleted);
            var player = open.Result.Session!;
            var save = _game.SaveTurnAsync(player, "story", "one");
            yield return new WaitUntil(() => save.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, save.Result);
            store.BeforePublish = _ => AiNative.Save.SaveStatus.Unavailable;
            var load = _game.LoadTurnAsync(player, "story", "one");
            yield return new WaitUntil(() => load.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Unavailable, load.Result.ContinueStatus);
            var installed = _game.Session;
            store.BeforePublish = null;
            _game.Restart();
            yield return new WaitUntil(() => !_game.SaveBusy);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, load.Result.ContinueStatus);
            Assert.AreNotSame(installed, _game.Session);
        }

        [UnityTest]
        public IEnumerator InvalidTurnAndExpiredRetryPreserveTheCurrentMatch()
        {
            var store = new AiNative.Save.MemorySaveStore();
            var open = AiNative.Save.ProfileSession.CreateProfileAsync(store,
                new AiNative.Save.SaveRegistry(GridUiApplication.Turn), "bad");
            yield return new WaitUntil(() => open.IsCompleted);
            var player = open.Result.Session!;
            var point = new AiNative.Save.SavePoint("story", "invalid");
            var corrupt = player.CommitAsync(player.Begin(point).Set(GridUiApplication.Turn, new byte[] { 123, 125 }).Describe("bad"));
            yield return new WaitUntil(() => corrupt.IsCompleted);
            Assert.IsTrue(corrupt.Result.Succeeded);
            var original = _game.Session;
            var invalid = _game.LoadTurnAsync(player, "story", "invalid");
            yield return new WaitUntil(() => invalid.IsCompleted);
            Assert.IsFalse(invalid.Result.Installed);
            Assert.IsNull(invalid.Result.ContinueStatus);
            Assert.AreSame(original, _game.Session);

            var save = _game.SaveTurnAsync(player, "story", "one");
            yield return new WaitUntil(() => save.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, save.Result);
            store.BeforePublish = _ => AiNative.Save.SaveStatus.Unavailable;
            var load = _game.LoadTurnAsync(player, "story", "one");
            yield return new WaitUntil(() => load.IsCompleted);
            Assert.IsTrue(load.Result.Installed);
            store.BeforePublish = null;
            var old = _game.Session;
            _game.StartMatch();
            Assert.AreNotSame(old, _game.Session);
            var restarted = _game.Session;
            var before = player.Image;
            var retry = load.Result.RetryContinueAsync();
            yield return new WaitUntil(() => retry.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Conflict, retry.Result);
            Assert.AreSame(before, player.Image);
            Assert.AreSame(restarted, _game.Session);
        }

        [UnityTest]
        public IEnumerator SaveTurnAndRestoreWithCandidate()
        {
            var open = AiNative.Save.ProfileSession.CreateProfileAsync(new AiNative.Save.MemorySaveStore(),
                new AiNative.Save.SaveRegistry(GridUiApplication.Turn), "test");
            yield return new WaitUntil(() => open.IsCompleted);
            var session = open.GetAwaiter().GetResult().Session;
            var save = _game.SaveTurnAsync(session, "test", "turn");
            yield return new WaitUntil(() => save.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, save.GetAwaiter().GetResult());
            var previous = _game.Session;
            var load = _game.LoadTurnAsync(session, "test", "turn");
            yield return new WaitUntil(() => load.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, load.Result.LoadStatus);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, load.Result.ContinueStatus);
            Assert.AreNotSame(previous, _game.Session);
            Assert.AreEqual(0, _game.Session.Tick);
        }

        [UnityTest]
        public IEnumerator PendingInputBlocksLoadAndPositionRetriesDoNotReinstall()
        {
            var store = new AiNative.Save.MemorySaveStore();
            var opening = AiNative.Save.ProfileSession.CreateProfileAsync(store,
                new AiNative.Save.SaveRegistry(GridUiApplication.Turn), "retry");
            yield return new WaitUntil(() => opening.IsCompleted);
            var session = opening.GetAwaiter().GetResult().Session;
            var save = _game.SaveTurnAsync(session, "play", "one");
            yield return new WaitUntil(() => save.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, save.GetAwaiter().GetResult());
            save = _game.SaveTurnAsync(session, "story", "auto");
            yield return new WaitUntil(() => save.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, save.GetAwaiter().GetResult());
            var before = session!.Image;
            _game.Submit(new EndTurn(_game.Frames.Presented.State.ActiveSide));
            Assert.AreEqual(AiNative.Save.SaveStatus.Busy, _game.LoadTurnAsync(session, "play", "one").GetAwaiter().GetResult().LoadStatus);
            _game.SecondsPerEvent = 0;
            _game.Advance();
            yield return new WaitUntil(() => _game.Frames.Presented.Tick == 1);
            var missing = _game.LoadTurnAsync(session, "play", "missing");
            yield return new WaitUntil(() => missing.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.NotFound, missing.GetAwaiter().GetResult().LoadStatus);
            Assert.AreSame(before, session.Image);
            store.BeforePublish = image => image.ParentId == before.CommitId ?
                AiNative.Save.SaveStatus.Success : AiNative.Save.SaveStatus.InsufficientSpace;
            var load = _game.LoadTurnAsync(session, "play", "one");
            yield return new WaitUntil(() => load.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, load.GetAwaiter().GetResult().LoadStatus);
            Assert.IsTrue(_game.PositionPending);
            Assert.AreEqual("auto", session.ContinuePoint!.Id);
            const string last = "points/story/auto/turn";
            Assert.IsTrue(before.Blocks[last].SameContent(session.Image.Blocks[last]));
            Assert.IsTrue(session.Image.Blocks.ContainsKey("points/story/auto-previous/turn"));
            var installed = _game.Session;
            var retry = _game.RetryPositionAsync();
            yield return new WaitUntil(() => retry.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.InsufficientSpace, retry.GetAwaiter().GetResult());
            Assert.IsTrue(_game.PositionPending);
            store.BeforePublish = null;
            retry = _game.RetryPositionAsync();
            yield return new WaitUntil(() => retry.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, retry.GetAwaiter().GetResult());
            Assert.IsFalse(_game.PositionPending);
            Assert.AreEqual("one", session.ContinuePoint!.Id);
            Assert.AreSame(installed, _game.Session);
        }

        [UnityTest]
        public IEnumerator ExitRetriesTheOriginalFailedPointEvenWithoutAnotherTurn()
        {
            var store = new AiNative.Save.MemorySaveStore();
            var opening = AiNative.Save.ProfileSession.CreateProfileAsync(store,
                new AiNative.Save.SaveRegistry(GridUiApplication.Turn), "retry");
            yield return new WaitUntil(() => opening.IsCompleted);
            var session = opening.GetAwaiter().GetResult().Session!;
            store.BeforePublish = _ => AiNative.Save.SaveStatus.InsufficientSpace;
            var save = _game.SaveTurnAsync(session, "story", "manual");
            yield return new WaitUntil(() => save.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.InsufficientSpace, save.GetAwaiter().GetResult());
            Assert.IsTrue(_game.SaveFailed);
            Assert.AreEqual(AiNative.Save.SaveStatus.Busy,
                _game.SaveTurnAsync(session, "story", "auto").GetAwaiter().GetResult());
            store.BeforePublish = null;
            var exit = _game.SaveBeforeExitAsync();
            yield return new WaitUntil(() => exit.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, exit.GetAwaiter().GetResult());
            Assert.IsFalse(_game.SaveFailed);
            Assert.AreEqual("manual", session.ContinuePoint!.Id);
            CollectionAssert.IsEmpty(session.DirtyKeys);
            var close = session.CloseAsync();
            yield return new WaitUntil(() => close.IsCompleted);
            Assert.AreEqual(AiNative.Save.SaveStatus.Success, close.GetAwaiter().GetResult());
        }

        [UnitySetUp]
        public IEnumerator LoadScene()
        {
            Assert.IsTrue(Application.isPlaying);
            yield return SceneManager.LoadSceneAsync("GridGameSingle");
            yield return null;
            _game = Object.FindFirstObjectByType<GridGameBootstrap>();
            Assert.NotNull(_game);
            yield return WaitForHud(_game);
            Assert.AreEqual(0, _game.Frames.Presented.Tick);
            _output = Environment.GetEnvironmentVariable("AINATIVE_GRID_EVIDENCE") ?? Path.Combine(Application.temporaryCachePath, "grid-verification");
            _inputs = Environment.GetEnvironmentVariable("AINATIVE_GRID_INPUTS") ?? Application.streamingAssetsPath;
            Directory.CreateDirectory(_output);
            CollectionAssert.AreEqual(File.ReadAllBytes(Path.Combine(Application.streamingAssetsPath, "grid.scenario.json")),
                File.ReadAllBytes(Path.Combine(_inputs, "grid.scenario.json")));
#if UNITY_EDITOR
            string? reload = Environment.GetEnvironmentVariable("AINATIVE_DOMAIN_RELOAD");
            if (reload != null)
            {
                bool disabled = UnityEditor.EditorSettings.enterPlayModeOptionsEnabled &&
                    UnityEditor.EditorSettings.enterPlayModeOptions.HasFlag(UnityEditor.EnterPlayModeOptions.DisableDomainReload);
                Assert.AreEqual(reload == "off", disabled);
            }
#endif
        }

        [UnityTest]
        public IEnumerator VirtualPointerRespectsHudAndPresentation()
        {
#if UNITY_EDITOR
            // The isolated verification editor can lose Game view focus. Route only this
            // test's virtual devices through the same Input System event path in that case.
            var settings = InputSystem.settings;
            var routing = settings.editorInputBehaviorInPlayMode;
            var background = settings.backgroundBehavior;
            bool isolated = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AINATIVE_GRID_EVIDENCE"));
#endif
            Mouse mouse = null!;
            Keyboard keyboard = null!;
            Touchscreen touch = null!;
            var hud = Object.FindFirstObjectByType<GridHud>();
            var overlay = (RectTransform)hud.EndTurn.transform;
            Vector3 original = overlay.position;
            Vector2 Cell(int x) => Camera.main.WorldToScreenPoint(new Vector3(x, 0));
            IEnumerator Down(int x)
            {
                InputSystem.QueueStateEvent(mouse, new MouseState { position = Cell(x) }.WithButton(MouseButton.Left));
                yield return null;
            }
            IEnumerator Up(int x)
            {
                InputSystem.QueueStateEvent(mouse, new MouseState { position = Cell(x) });
                yield return null;
            }
            try
            {
#if UNITY_EDITOR
                if (isolated)
                {
                    settings.editorInputBehaviorInPlayMode = InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView;
                    settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
                    // DeviceInput also listens to Application.focusChanged, independently of Input System routing.
                    UnityEditor.EditorWindow.FocusWindowIfItsOpen(typeof(UnityEditor.EditorWindow).Assembly.GetType("UnityEditor.GameView"));
                    yield return null;
                }
#endif
                // Create devices after the focus transition. Devices added while unfocused can be disabled.
                mouse = InputSystem.AddDevice<Mouse>();
                keyboard = InputSystem.AddDevice<Keyboard>();
                touch = InputSystem.AddDevice<Touchscreen>();
                InputSystem.EnableDevice(mouse);
                InputSystem.EnableDevice(keyboard);
                InputSystem.EnableDevice(touch);
                _game.SecondsPerEvent = .5f;
                InputSystem.QueueStateEvent(touch, new TouchState { touchId = 9, position = Cell(0),
                    phase = UnityEngine.InputSystem.TouchPhase.Began });
                InputSystem.QueueStateEvent(touch, new TouchState { touchId = 9, position = Cell(0),
                    phase = UnityEngine.InputSystem.TouchPhase.Canceled });
                yield return null;
                Assert.IsNull(_game.Selected, "A canceled contact is not a click");
                yield return Down(0);
                _game.StartMatch();
                yield return Up(0);
                Assert.IsNull(_game.Selected, "Old board contact survived restart");
                InputSystem.QueueStateEvent(touch, new TouchState { touchId = 1, position = Cell(0),
                    phase = UnityEngine.InputSystem.TouchPhase.Began });
                yield return null;
                Assert.AreEqual("Scene", _game.UiApplication.Controls.Devices.Pointers.Owner(1),
                    $"Touch down: focus={Application.isFocused}, ready={_game.UIReady}, busy={_game.SaveBusy}, " +
                    $"blocked={_game.UiApplication.BlocksPointer(Cell(0))}, touch={touch.primaryTouch.phase.ReadValue()}, " +
                    $"enabled={touch.enabled}, added={touch.added}, update={InputSystem.settings.updateMode}");
                InputSystem.QueueStateEvent(touch, new TouchState { touchId = 1, position = Cell(0),
                    phase = UnityEngine.InputSystem.TouchPhase.Ended });
                yield return null;
                Assert.AreEqual(1, _game.Selected);

                overlay.position += (Vector3)(Cell(1) - RectTransformUtility.WorldToScreenPoint(null, overlay.TransformPoint(overlay.rect.center)));
                Canvas.ForceUpdateCanvases();
                Assert.True(_game.UiApplication.BlocksPointer(Cell(1)));
                yield return Down(1);
                overlay.position = original;
                Canvas.ForceUpdateCanvases();
                yield return Up(1);
                Assert.AreEqual(0, _game.Session.Tick, "Moving the HUD cannot return a press to the board");
                yield return Down(1);
                yield return Up(1);
                Assert.AreEqual(1, _game.Session.Tick);
                Assert.Greater(_game.Frames.PendingCount, 0);
                yield return Down(2);
                yield return Up(2);
                double deadline = Time.realtimeSinceStartupAsDouble + 5;
                while (_game.Frames.PendingCount != 0 && Time.realtimeSinceStartupAsDouble < deadline) { yield return null; }
                Assert.AreEqual(1, _game.Frames.Presented.Tick);
                Assert.AreEqual(1, _game.Session.Tick);
                hud.EndTurn.Select();
                InputSystem.QueueStateEvent(keyboard, new KeyboardState(Key.Enter));
                yield return null;
                InputSystem.QueueStateEvent(keyboard, new KeyboardState());
                yield return null;
                Assert.AreEqual(2, _game.Session.Tick, "One UI submit must advance exactly once");
            }
            finally
            {
                if (overlay != null) { overlay.position = original; }
                if (mouse != null) { InputSystem.RemoveDevice(mouse); }
                if (keyboard != null) { InputSystem.RemoveDevice(keyboard); }
                if (touch != null) { InputSystem.RemoveDevice(touch); }
#if UNITY_EDITOR
                if (isolated)
                {
                    settings.backgroundBehavior = background;
                    settings.editorInputBehaviorInPlayMode = routing;
                }
#endif
            }
        }

        private static IEnumerator WaitForHud(GridGameBootstrap game)
        {
            float deadline = Time.realtimeSinceStartup + 20;
            while (!game.UIReady && game.UIError == null && Time.realtimeSinceStartup < deadline) { yield return null; }
            Assert.IsNull(game.UIError);
            Assert.True(game.UIReady, "HUD did not finish loading");
            yield return null; // 等待 Open 提交后的表现刷新
        }

#if UNITY_EDITOR
        [Test]
        public void DamageTrialRestoresPositionAndReplaysEachBranch()
        {
            var controls = _game.TrialControls!;
            _game.Submit(new Move(Side.A, 1, AiNative.GridGame.MoveDirection.Right));
            Assert.AreEqual("PendingCommands", Assert.Throws<ProtocolException>(() => controls.Begin())!.Code);
            _game.Advance();
            var original = _game.Session;
            var trial = controls.Begin();
            string hash = trial.ConfigHash;
            var invalid = JsonData.Parse(System.Text.Encoding.UTF8.GetBytes(trial.WithValue(3).GetRawText()
                .Replace("\"actionPointsPerTurn\":2", "\"actionPointsPerTurn\":1")));
            Assert.AreEqual("RestartRequired", Assert.Throws<ProtocolException>(() => controls.Switch(1, hash, invalid))!.Code);
            Assert.AreSame(original, _game.Session);
            controls.Switch(1, hash, trial.WithValue(3));
            Assert.AreNotSame(original, _game.Session);
            Assert.AreEqual(0, _game.Frames.PendingCount);
            Assert.AreEqual(1, _game.Frames.Presented.Tick);
            Assert.AreEqual(1, _game.Frames.Presented.State.ActionPoints);
            Assert.AreEqual(4, _game.Frames.Presented.State.Units.Single(u => u.Id == 2).Health);
            int AttackOnce()
            {
                _game.Submit(new Attack(Side.A, 1, 2));
                _game.Advance();
                return _game.Session.CaptureObservation().State.Units.Single(u => u.Id == 2).Health;
            }
            Assert.AreEqual(1, AttackOnce());
            controls.Switch(2, trial.ConfigHash, null);
            Assert.IsTrue(_game.Unsaved, "Restoring a trial must not mark the original turn saved.");
            Assert.AreEqual(hash, trial.ConfigHash);
            Assert.AreEqual(0, _game.Frames.PendingCount);
            Assert.AreEqual(4, _game.Frames.Presented.State.Units.Single(u => u.Id == 2).Health);
            Assert.AreEqual(2, AttackOnce());
            var record = trial.Export();
            Assert.AreEqual(3, record.GetProperty("segments").GetArrayLength());
            controls.Verify(record);
            File.WriteAllText(Path.Combine(_output, "damage.trials.json"), record.GetRawText());
            _game.StartMatch();
            Assert.IsNull(_game.TrialControls!.Active);
        }
#endif

        [Test]
        public void LocalReloadValidatesAllGroupsAndChangesOnlyTheNextMatch()
        {
            string temporary = Path.Combine(Application.temporaryCachePath, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temporary);
            try
            {
                string source = Path.Combine(Application.streamingAssetsPath, "Config");
                foreach (string path in Directory.GetFiles(source, "*.json"))
                { File.Copy(path, Path.Combine(temporary, Path.GetFileName(path))); }
                string common = Path.Combine(temporary, "Common.json");
                string manifest = Path.Combine(temporary, "manifest.json");
                string originalVersion = _game.MatchVersion;
                Assert.AreEqual(2, _game.Configuration.GetProperty("attackDamage").GetInt32());
                string hash = AiNative.Config.ConfigPlan.Hash(File.ReadAllBytes(common));
                File.WriteAllText(common, File.ReadAllText(common).Replace("\"attackDamage\":2", "\"attackDamage\":4"));
                Assert.Throws<FormatException>(() => _game.ReloadGameConfig(temporary));
                Assert.AreEqual(originalVersion, _game.NextVersion);
                string updated = File.ReadAllText(manifest).Replace(hash, AiNative.Config.ConfigPlan.Hash(File.ReadAllBytes(common)));
                int end = updated.IndexOf(",\"contentVersion\"", StringComparison.Ordinal);
                byte[] payload = System.Text.Encoding.UTF8.GetBytes(updated.Substring(0, end) + "}");
                File.WriteAllText(manifest, updated.Replace(originalVersion, AiNative.Config.ConfigPlan.Hash(payload)));
                _game.ReloadGameConfig(temporary);
                Assert.AreNotEqual(originalVersion, _game.NextVersion);
                Assert.AreEqual(originalVersion, _game.MatchVersion);
                Assert.AreEqual(2, _game.Configuration.GetProperty("attackDamage").GetInt32());
                _game.StartMatch();
                Assert.AreEqual(4, _game.Configuration.GetProperty("attackDamage").GetInt32());
                Assert.AreEqual(_game.NextVersion, _game.MatchVersion);
            }
            finally
            {
                Directory.Delete(temporary, true);
                _game.ReloadGameConfig();
            }
        }

        [UnityTest] public IEnumerator FastPresentationMatchesActualOperations() => Record(false);
        [UnityTest] public IEnumerator SlowPresentationMatchesActualOperations() => Record(true);

        private static IEnumerator WaitForUiIdle(GridUiApplication app)
        {
            float deadline = Time.realtimeSinceStartup + 20;
            while (!app.Idle && Time.realtimeSinceStartup < deadline) { yield return null; }
            Assert.True(app.Idle, "UI cleanup did not drain");
            Assert.IsNull(app.LastError);
        }

        [UnityTest]
        public IEnumerator UiModuleOwnsHudAndReleasesResourcesOnDisconnect()
        {
            var app = _game.UiApplication;
            Assert.True(app.Core.IsRunning);
            Assert.True(app.UI.TryGet<GridHud>(out var hud, out var handle));
            Assert.AreEqual(1, app.UI.GetDiagnostics().WindowCount);
            Assert.Greater(app.Assets.GetDiagnostics().Bundles.Count, 0, "HUD must come from real bundles");
            var tile = GameObject.Find("Tile 0,0").GetComponent<SpriteRenderer>();
            var unit = GameObject.Find("A1").GetComponent<SpriteRenderer>();
            Assert.AreEqual("Square", tile.sprite.name);
            Assert.AreEqual("Tower", unit.sprite.name);
            Assert.AreSame(tile.sharedMaterial, unit.sharedMaterial);
            var oldEndTurn = hud.EndTurn.onClick;
            var oldRestart = hud.Restart.onClick;
            var oldSession = _game.Session;
            _game.enabled = false;
            oldEndTurn.Invoke(); oldRestart.Invoke();
            Assert.Throws<ObjectDisposedException>(() => oldSession.CaptureObservation());
            yield return WaitForUiIdle(app);
            Assert.AreEqual(0, app.UI.GetDiagnostics().WindowCount);
            Assert.AreEqual(0, app.UI.GetDiagnostics().PendingOperations);
            Assert.AreEqual(0, app.UI.GetDiagnostics().FailedCleanupCount);
            var assets = app.Assets.GetDiagnostics();
            Assert.AreEqual(0, assets.Bundles.Count);
            Assert.AreEqual(0, assets.Resources.Count);
            Assert.AreEqual(0, assets.PendingOperations);
            Assert.AreEqual(0, assets.Errors.Count);
            Assert.AreEqual(2, assets.Ownership.Owners.Count, "only application and fresh UI scopes remain");
            Assert.True(assets.Ownership.Owners.All(owner => owner.Kind == "scope"));
            Assert.True(hud == null);
            _game.enabled = true;
            yield return WaitForHud(_game);
            oldEndTurn.Invoke(); oldRestart.Invoke();
            Assert.AreEqual(0, _game.Session.Tick);
            Assert.AreEqual(AiNative.UnityCore.UI.UIError.InvalidHandle, app.UI.BringToFront(handle).Error);
            Assert.True(app.UI.TryGet<GridHud>(out var next, out _));
            next.EndTurn.onClick.Invoke();
            Assert.AreEqual(1, _game.Session.Tick, "exactly one current Presenter handles the command");
        }

        [UnityTest]
        public IEnumerator LoadingDisconnectAndImmediateReattachKeepOnlyCurrentHud()
        {
            var app = _game.UiApplication;
            _game.enabled = false;
            yield return WaitForUiIdle(app);
            _game.enabled = true;
            Assert.False(_game.UIReady, "real bundle load should still be pending in this frame");
            Assert.IsNull(_game.Session, "The match starts after board resources load");
            _game.enabled = false;
            _game.enabled = true;
            yield return WaitForHud(_game);
            yield return WaitForUiIdle(app);
            Assert.AreEqual(1, app.UI.GetDiagnostics().WindowCount);
            Assert.AreEqual(0, app.UI.GetDiagnostics().PendingOperations);
            Assert.AreEqual(0, app.UI.GetDiagnostics().FailedCleanupCount);
            Assert.AreEqual(1, Object.FindObjectsByType<GridHud>(FindObjectsSortMode.None).Length);
            Assert.AreEqual(1, Object.FindObjectsByType<EventSystem>(FindObjectsSortMode.None).Length);
            Assert.AreEqual(0, _game.Session.Tick);
            Assert.AreEqual(0, app.Assets.GetDiagnostics().Errors.Count);
        }

        [UnityTest]
        public IEnumerator DuplicateApplicationLeavesCurrentMatchAndInputAlive()
        {
            var owner = _game.UiApplication;
            Assert.Throws<InvalidOperationException>(() => GridUiApplication.Create());
            yield return null;
            Assert.True(owner.Core.IsRunning);
            Assert.AreSame(owner.Events, EventSystem.current);
            Assert.AreEqual(1, Object.FindObjectsByType<GridUiApplication>(FindObjectsSortMode.None).Length);
            Assert.IsTrue(owner.UI.TryGet<GridHud>(out var hud, out _));
            hud.EndTurn.onClick.Invoke();
            Assert.AreEqual(1, _game.Session.Tick);
        }

        [UnityTest]
        public IEnumerator MissingBoardReleasesHudAndAllowsNextConnection()
        {
            var app = _game.UiApplication;
            _game.enabled = false;
            yield return WaitForUiIdle(app);
            var model = new GridHudModel(() => Assert.Fail(), () => Assert.Fail());
            LogAssert.Expect(LogType.Exception, new System.Text.RegularExpressions.Regex("Unknown address"));
            app.Attach(model, "Assets/Art/MissingBoard", _ => Assert.Fail("Missing artwork started a match"));
            yield return WaitForUiIdle(app);
            var error = model.Error as AiNative.UnityCore.Assets.AssetException;
            Assert.AreEqual("AddressNotFound", error?.Code);
            Assert.AreEqual("Assets/Art/MissingBoard", error?.Address);
            Assert.False(model.Ready);
            Assert.AreEqual(0, app.UI.GetDiagnostics().WindowCount);
            Assert.AreEqual(0, app.Assets.GetDiagnostics().Resources.Count);
            Assert.AreEqual(0, app.Assets.GetDiagnostics().Bundles.Count);
            app.Detach(model);
            _game.enabled = true;
            yield return WaitForHud(_game);
            Assert.AreEqual(0, _game.Session.Tick);
        }

        [UnityTest]
        public IEnumerator SceneReloadReusesApplicationAndReplacesHudSession()
        {
            var app = _game.UiApplication;
            var events = app.Events;
            var oldSession = _game.Session;
            Assert.True(app.UI.TryGet<GridHud>(out var oldHud, out var oldHandle));
            yield return SceneManager.LoadSceneAsync("GridGameSingle");
            _game = Object.FindFirstObjectByType<GridGameBootstrap>();
            yield return WaitForHud(_game);
            Assert.AreSame(app, _game.UiApplication);
            Assert.AreSame(events, app.Events);
            Assert.True(oldHud == null);
            Assert.Throws<ObjectDisposedException>(() => oldSession.CaptureObservation());
            Assert.AreEqual(AiNative.UnityCore.UI.UIError.InvalidHandle, app.UI.BringToFront(oldHandle).Error);
            Assert.AreEqual(1, app.UI.GetDiagnostics().WindowCount);
            Assert.AreEqual(1, Object.FindObjectsByType<EventSystem>(FindObjectsSortMode.None).Length);
            Assert.AreEqual(0, _game.Session.Tick);
        }

        [Test]
        public void HudWithoutMatchAllowsRetryWhenReadyAndRevokesCommandsOnDetach()
        {
            Assert.True(_game.UiApplication.UI.TryGet<GridHud>(out var source, out _));
            var view = Object.Instantiate(source);
            int restarts = 0;
            var model = new GridHudModel(() => Assert.Fail("No match may advance"), () => restarts++);
            var presenter = new GridHudPresenter(view, model, _game.UiApplication);
            try
            {
                presenter.Bind(); presenter.Resume();
                model.ShowFailure("Scenario could not be loaded");
                Assert.False(view.Restart.interactable);
                model.MarkReady();
                Assert.True(view.Restart.interactable, "Retry must not depend on a later gameplay Draw");
                Assert.False(view.EndTurn.interactable);
                view.Restart.onClick.Invoke();
                Assert.AreEqual(1, restarts);
                model.Dispose();
                Assert.False(view.Restart.interactable);
                view.Restart.onClick.Invoke(); view.EndTurn.onClick.Invoke();
                Assert.AreEqual(1, restarts);
            }
            finally { presenter.Suspend(); presenter.Unbind(); model.Dispose(); Object.DestroyImmediate(view.gameObject); }
        }

        [UnityTest]
        public IEnumerator MovementAndHitFeedbackUseRenderedFramesWithoutExtraTicks()
        {
            float previousDelta = Time.captureDeltaTime;
            try
            {
                Time.captureDeltaTime = .05f;
                _game.SecondsPerEvent = .4f;
                void Tile(int x, int y) => _game.HandlePointer(Camera.main.WorldToScreenPoint(new Vector3(x, y)));
                var mover = GameObject.Find("A1").GetComponent<SpriteRenderer>();
                var target = GameObject.Find("B2").GetComponent<SpriteRenderer>();
                Tile(0, 0);
                Tile(1, 0);
                bool interpolated = false;
                for (int i = 0; _game.Frames.PendingCount != 0 && i < 30; i++)
                {
                    yield return null;
                    float x = mover.transform.localPosition.x;
                    interpolated |= x > 0 && x < 1;
                }
                Assert.True(interpolated);
                Assert.AreEqual(1, mover.transform.localPosition.x);
                Assert.AreEqual(1, _game.Session.Tick);
                Tile(2, 0);
                bool flash = false;
                for (int i = 0; _game.Frames.PendingCount != 0 && i < 30; i++)
                {
                    yield return null;
                    flash |= target.color == Color.white;
                }
                Assert.True(flash);
                Assert.AreNotEqual(Color.white, target.color);
                Assert.AreEqual(2, _game.Frames.Presented.Tick);
            }
            finally
            {
                Time.captureDeltaTime = previousDelta;
            }
        }

        private IEnumerator Record(bool slow)
        {
            _game.SecondsPerEvent = slow ? .4f : 0;
            var commands = CommandFile.Read(JsonData.Parse(File.ReadAllBytes(Path.Combine(_inputs, "grid.commands.json"))), _game.Module);
            var simulated = new List<Observation<GridGameView>> { _game.Frames.Presented };
            var operations = new List<int>();
            var presentations = new List<int>();
            RecordedRun? result = null;
            int backlog = 0;
            var session = _game.Session;
            var steps = HostVerification.RecordSteps(_game.Module, _game.Configuration, session, commands, Identity(),
                command => _game.Submit(_game.Module.DecodePlayCommand(command)),
                () =>
                {
                    var frame = _game.Advance();
                    simulated.Add(frame.Observation);
                    return session.EncodeTick(frame);
                }, recorded => result = recorded);

            void CheckScreen()
            {
                var frame = _game.Frames.Presented;
                if (frame.Tick == presentations.Count)
                {
                    Assert.AreSame(simulated[(int)frame.Tick], frame);
                    presentations.Add(Time.frameCount);
                }
                else
                {
                    Assert.AreEqual(presentations.Count - 1, frame.Tick, "skipped a presented Tick");
                }
            }
            foreach (var checkpoint in steps)
            {
                CheckScreen();
                if (operations.Count > 0)
                {
                    Assert.Greater(Time.frameCount, operations.Last());
                }
                operations.Add(Time.frameCount);
                backlog = Math.Max(backlog, _game.Frames.PendingCount);
                Assert.AreEqual(_game.Session.Tick, StateCodec.Long(checkpoint.GetProperty("runtime"), "tick"));
                yield return null;
            }
            float deadline = Time.realtimeSinceStartup + 20;
            while (_game.Frames.PendingCount != 0)
            {
                Assert.Less(Time.realtimeSinceStartup, deadline);
                CheckScreen();
                yield return null;
            }
            CheckScreen();
            Assert.AreEqual(9, presentations.Count);
            Assert.AreEqual(16, operations.Count);
            Assert.AreEqual(slow, backlog > 1);
            Assert.AreEqual(6, result!.Accepted);
            Assert.AreEqual(1, result.Rejected);
            Assert.AreEqual(Side.A, _game.Frames.Presented.State.Winner);
            foreach (var checkpoint in result.Replay.GetProperty("checkpoints").EnumerateArray())
            {
                if (checkpoint.GetProperty("result").GetProperty("kind").GetString() != "tick")
                {
                    continue;
                }
                int tick = (int)StateCodec.Long(checkpoint.GetProperty("runtime"), "tick");
                var view = simulated[tick].State;
                var state = checkpoint.GetProperty("state");
                Assert.AreEqual(view.ActiveSide.ToString(), state.GetProperty("activeSide").GetString());
                Assert.AreEqual(view.Winner?.ToString(), state.GetProperty("winner").GetString());
                Assert.AreEqual(view.TurnIndex, StateCodec.Long(state, "turnIndex"));
                Assert.AreEqual(view.ActionPoints, state.GetProperty("actionPoints").GetInt32());
                var units = state.GetProperty("units");
                Assert.AreEqual(view.Units.Count, units.GetArrayLength());
                for (int i = 0; i < view.Units.Count; i++)
                {
                    var unit = view.Units[i];
                    var saved = units[i];
                    Assert.AreEqual(unit.Id, saved.GetProperty("id").GetInt32());
                    Assert.AreEqual(unit.Side.ToString(), saved.GetProperty("side").GetString());
                    Assert.AreEqual(unit.Health, saved.GetProperty("health").GetInt32());
                    Assert.AreEqual(unit.Position.X, saved.GetProperty("position").GetProperty("x").GetInt32());
                    Assert.AreEqual(unit.Position.Y, saved.GetProperty("position").GetProperty("y").GetInt32());
                }
            }
            string speed = slow ? "slow" : "fast";
            File.WriteAllBytes(Path.Combine(_output, $"play-{speed}.replay.json"), JsonData.CanonicalBytes(result.Replay));
            File.WriteAllText(Path.Combine(_output, $"play-{speed}.frames.json"), JsonData.Write(w =>
            {
                w.WriteStartObject();
                w.WriteBoolean("isPlaying", Application.isPlaying);
                w.WriteString("scene", _game.gameObject.scene.path);
                w.WriteNumber("peakQueuedTicks", backlog);
                w.WriteStartArray("operationFrames");
                foreach (int value in operations) { w.WriteNumberValue(value); }
                w.WriteEndArray();
                w.WriteStartArray("presentedFrames");
                foreach (int value in presentations) { w.WriteNumberValue(value); }
                w.WriteEndArray();
                w.WriteEndObject();
            }).GetRawText());
        }

        private HostEnvironment Identity()
        {
            var assemblies = new List<Assembly>
            {
                typeof(GridPlayTests).Assembly, typeof(GridGameBootstrap).Assembly, typeof(PlayHost<,>).Assembly,
                typeof(Application).Assembly, typeof(Button).Assembly, typeof(RuntimeState).Assembly, typeof(IGameModule).Assembly,
                typeof(JsonDocument).Assembly, typeof(System.Text.Encodings.Web.JavaScriptEncoder).Assembly,
                typeof(System.IO.Pipelines.PipeReader).Assembly
            };
            assemblies.AddRange(_game.Module.CodeTypes.Select(t => t.Assembly));
            foreach (var reference in typeof(JsonDocument).Assembly.GetReferencedAssemblies())
            {
                if (reference.Name == "Microsoft.Bcl.AsyncInterfaces" || reference.Name == "System.Runtime.CompilerServices.Unsafe")
                {
                    assemblies.Add(Assembly.Load(reference));
                }
            }
            Assert.IsFalse(AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name.StartsWith("AiNative.Physics", StringComparison.Ordinal)));
            return new HostEnvironment("Unity Play " + Application.unityVersion + " / Mono " + Environment.Version,
                Application.platform.ToString(), RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(), JsonData.Write(w =>
                {
                    w.WriteStartObject();
                    foreach (var a in assemblies.Distinct())
                    {
                        w.WriteString(a.GetName().Name, JsonData.Hash(File.ReadAllBytes(a.Location)));
                    }
                    w.WriteEndObject();
                }));
        }

        [UnityTest]
        public IEnumerator BoardAndHudFinishMatchAndReleaseOnRestartAndUnload()
        {
            _game.SecondsPerEvent = 0;
            void Tile(int x, int y) => _game.HandlePointer(Camera.main.WorldToScreenPoint(new Vector3(x, y)));
            var hud = Object.FindFirstObjectByType<GridHud>();
            void Press(Button button)
            {
                var screen = RectTransformUtility.WorldToScreenPoint(null, button.transform.TransformPoint(((RectTransform)button.transform).rect.center));
                var data = new PointerEventData(EventSystem.current) { position = screen, button = PointerEventData.InputButton.Left };
                var hits = new List<RaycastResult>();
                EventSystem.current.RaycastAll(data, hits);
                Assert.AreSame(button.gameObject, ExecuteEvents.GetEventHandler<IPointerClickHandler>(hits[0].gameObject));
                long before = _game.Session.Tick;
                _game.HandlePointer(screen);
                Assert.AreEqual(before, _game.Session.Tick);
                ExecuteEvents.Execute(button.gameObject, data, ExecuteEvents.pointerClickHandler);
            }
            Tile(0, 0);
            Assert.AreEqual(1, _game.Selected);
            yield return null;
            Assert.AreEqual(0, _game.Session.Tick);
            // 在一次合法移动的点击位置覆盖实际 HUD 目标，若绕过 UI 射线检测便会推进对局。
            RectTransform overlay = (RectTransform)hud.EndTurn.transform;
            Vector3 originalPosition = overlay.position;
            var destination = Camera.main.WorldToScreenPoint(new Vector3(1, 0));
            overlay.position += (Vector3)((Vector2)destination - RectTransformUtility.WorldToScreenPoint(null, overlay.TransformPoint(overlay.rect.center)));
            Canvas.ForceUpdateCanvases();
            Assert.True(_game.UiApplication.BlocksPointer(destination));
            _game.HandlePointer(destination);
            Assert.AreEqual(0, _game.Session.Tick);
            overlay.position = originalPosition;
            Canvas.ForceUpdateCanvases();
            Tile(1, 0);
            yield return null;
            Tile(2, 0);
            yield return null;
            Assert.AreEqual(2, _game.Frames.Presented.Tick);
            Assert.AreEqual(2, _game.Frames.Presented.State.Units.Single(u => u.Id == 2).Health);
            string png = Path.Combine(_output, "game-tick-2.png");
            if (File.Exists(png)) { File.Delete(png); }
            ScreenCapture.CaptureScreenshot(png);
            float deadline = Time.realtimeSinceStartup + 15;
            while (!File.Exists(png) || new FileInfo(png).Length < 100)
            {
                Assert.Less(Time.realtimeSinceStartup, deadline, "Game view capture timed out");
                yield return null;
            }
            var captured = new Texture2D(2, 2);
            try
            {
                Assert.True(captured.LoadImage(File.ReadAllBytes(png)));
                int coloredPieces = 0;
                for (int y = captured.height / 5; y < captured.height * 4 / 5; y++)
                for (int x = captured.width * 3 / 8; x < captured.width * 5 / 8; x++)
                {
                    Color pixel = captured.GetPixel(x, y);
                    if ((pixel.g > .6f && pixel.r < .6f && pixel.b > .4f) ||
                        (pixel.r > .7f && pixel.g < .65f && pixel.b < .65f)) { coloredPieces++; }
                }
                Assert.Greater(coloredPieces, 20, "Sprite tint/texture must render colored pieces in the board, not white tiles.");
            }
            finally { UnityEngine.Object.Destroy(captured); }
            Assert.AreEqual(2, _game.Frames.Presented.Tick);
            Press(hud.EndTurn);
            yield return null;
            Tile(2, 0);
            Tile(1, 0);
            yield return null;
            Press(hud.EndTurn);
            yield return null;
            Tile(1, 0);
            Tile(2, 0);
            yield return null;
            Assert.AreEqual(Side.A, _game.Frames.Presented.State.Winner);
            var old = _game.Session;
            var queue = _game.Frames;
            _game.Advance();
            var stale = queue.BeginNext() ?? throw new InvalidOperationException("missing queued frame");
            JsonElement oversized = JsonData.Write(w =>
            {
                w.WriteStartObject();
                foreach (var property in _game.Configuration.EnumerateObject())
                {
                    if (property.Name == "width" || property.Name == "height")
                    {
                        w.WriteNumber(property.Name, 100000);
                    }
                    else
                    {
                        property.WriteTo(w);
                    }
                }
                w.WriteEndObject();
            });
            Assert.Throws<InvalidOperationException>(() => _game.ReplaceMatch(oversized));
            Assert.AreSame(old, _game.Session);
            Assert.True(queue.IsActive(stale));
            var camera = Camera.main;
            camera.orthographic = false;
            try
            {
                Assert.Throws<InvalidOperationException>(() => _game.ReplaceMatch(_game.Configuration));
                Assert.AreSame(old, _game.Session);
                Assert.True(queue.IsActive(stale));
                Assert.AreEqual(stale.Tick + 1, _game.Advance().Tick);
            }
            finally
            {
                camera.orthographic = true;
            }
            Press(hud.Restart);
            Assert.AreSame(old, _game.Session, "An unsettled presentation cannot be saved and restarted.");
            // Exercise the low-level teardown with a deliberately outstanding presentation.
            _game.StartMatch();
            Assert.AreEqual(0, _game.Frames.Presented.Tick);
            Assert.False(queue.Complete(stale));
            Assert.Throws<ObjectDisposedException>(() => old.CaptureObservation());
            var next = _game.Session;
            yield return new WaitForSecondsRealtime(GridUiApplication.ResultDisplaySeconds + 0.2f);
            Assert.True(_game != null && _game.Session == next, "The previous match returned the restarted game to the menu.");
            _game.enabled = false;
            Assert.Throws<ObjectDisposedException>(() => next.CaptureObservation());
            _game.enabled = true;
            yield return WaitForHud(_game);
            next = _game.Session;
            yield return SceneManager.LoadSceneAsync("GridGameSingle");
            Assert.Throws<ObjectDisposedException>(() => next.CaptureObservation());
        }
    }
}
