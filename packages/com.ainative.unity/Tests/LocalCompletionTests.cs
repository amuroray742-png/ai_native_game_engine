using System;
using System.Collections.Generic;
using System.Text.Json;
using AiNative.Core;
using AiNative.Hosting;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AiNative.Unity.Tests
{
    public sealed class LocalCompletionTests
    {
        [Test]
        public void BothHostsKeepFractionalTimePauseAndCatchUpFourAtATime()
        {
            using var host = new PlayHost<string, long>();
            host.Replace(() => new CounterSession());
            var view = CreateView();
            try
            {
                void Frame(double seconds, long expected, bool paused = false)
                {
                    host.Pump(seconds, paused);
                    view.Pump(seconds);
                    Assert.AreEqual(expected, host.Realtime.Current.Tick);
                    Assert.AreEqual(expected, view.Game.Tick);
                    Assert.AreEqual(expected, view.LocalRevision);
                }
                Frame(0, 0);
                Frame(.5 / 60, 0);
                Assert.True(view.TryPauseForLoad());
                Frame(10, 0, true);
                view.EndLoad(view.LocalGeneration - 1);
                Frame(1, 0, true);
                view.EndLoad(view.LocalGeneration);
                Frame(.5 / 60, 1);
                Frame(10d / 60, 5);
                Assert.False(view.TryPauseForLoad());
                Frame(0, 9);
                Frame(0, 11);
            }
            finally { Object.DestroyImmediate(view.gameObject); }
        }

        [Test]
        public void RecursivePumpCannotObtainAnotherFrameBudget()
        {
            using var host = new PlayHost<string, long>();
            host.Replace(() => new CounterSession());
            host.Pump(8d / 60, false, _ => Assert.Throws<InvalidOperationException>(() => host.Pump(1, false)));
            Assert.AreEqual(4, host.Realtime.Current.Tick);
            var view = CreateView();
            try
            {
                view.OnPresent = () =>
                {
                    view.OnPresent = null;
                    Assert.Throws<InvalidOperationException>(() => view.Pump(1));
                };
                view.Pump(8d / 60);
                Assert.AreEqual(4, view.Game.Tick);
                view.Pump(0);
                Assert.AreEqual(8, view.Game.Tick);
            }
            finally { Object.DestroyImmediate(view.gameObject); }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ClosingOrReplacingDuringPresentationEndsTheOldBatch(bool replace)
        {
            var view = CreateView();
            var old = view.Game;
            try
            {
                view.OnPresent = () =>
                {
                    view.OnPresent = null;
                    if (replace)
                    {
                        view.Game = new FinishesOnFirstStep(60, false);
                        Assert.True(view.ReplaceLocal(view.Game));
                        Assert.Throws<InvalidOperationException>(() => view.Pump(1));
                    }
                    else { view.StopGame(); }
                };
                view.Pump(1);
                Assert.AreEqual(1, old.Tick);
                Assert.AreEqual(replace, view.IsLocal);
                if (replace)
                {
                    view.Pump(0);
                    Assert.Zero(view.LocalRevision);
                    Assert.Zero(view.Game.Tick);
                }
            }
            finally { Object.DestroyImmediate(view.gameObject); }
        }

        [TestCase(0)]
        [TestCase(60)]
        public void UnexpectedSimulationFailureBlocksSavingAndFurtherInputUntilReplaced(int frequency)
        {
            var view = CreateView(frequency);
            try
            {
                view.Game.FailAdvance = true;
                Assert.Throws<InvalidOperationException>(() =>
                {
                    if (frequency == 0) { view.Click(); }
                    else { view.Pump(1d / 60); }
                });
                Assert.False(view.TryCaptureLocal(out _));
                Assert.True(view.LocalFaulted);
                Assert.False(view.CanSaveLocal, "A level-start checkpoint must not bypass a failed simulation");
                Assert.False(view.TryCaptureSnapshot(null, out _));
                Assert.False(view.TryPauseForLoad());
                long submitted = view.Game.Submitted;
                view.Click();
                view.Pump(1);
                Assert.AreEqual(submitted, view.Game.Submitted);
                Assert.Zero(view.LocalRevision);
                Assert.True(view.ReplaceLocal(new FinishesOnFirstStep(60, false)));
                Assert.False(view.LocalFaulted);
                view.Pump(1d / 60);
                Assert.AreEqual(1, view.LocalRevision);
                Assert.True(view.CanSaveLocal);
            }
            finally { Object.DestroyImmediate(view.gameObject); }
        }

        [Test]
        public void WinningStepCannotAdvanceAgainAfterObservationFails()
        {
            var view = new GameObject().AddComponent<CompletionTestView>();
            try
            {
                view.Game = new FinishesOnFirstStep(60);
                view.StartLocal();
                view.Game.FailObserve = true;
                int completions = 0;
                view.LocalEnded += () => completions++;
                Assert.Throws<InvalidOperationException>(() => view.Pump(1));
                view.Game.FailObserve = false;
                view.Pump(0);
                Assert.AreEqual(1, view.Game.Tick);
                Assert.AreEqual(1, completions);
                Assert.False(view.InputEnabled);
                Assert.False(view.CanSaveLocal);
            }
            finally { Object.DestroyImmediate(view.gameObject); }
        }

        [Test]
        public void WinningStepStillStopsInputAndNotifiesWhenPresentationFails()
        {
            var view = new GameObject().AddComponent<CompletionTestView>();
            try
            {
                view.Game = new FinishesOnFirstStep(60);
                view.StartLocal();
                int completions = 0;
                view.LocalEnded += () => completions++;
                view.OnPresent = () => throw new InvalidOperationException("display");
                Assert.Throws<InvalidOperationException>(() => view.Pump(1));
                Assert.True(view.LocalFinished);
                Assert.False(view.InputEnabled);
                Assert.AreEqual(1, completions);
                Assert.True(view.CanSaveLocal);
                Assert.True(view.TryPauseForLoad());
                view.EndLoad(view.LocalGeneration);
                view.Pump(1);
                Assert.AreEqual(1, view.Game.Tick);
            }
            finally { Object.DestroyImmediate(view.gameObject); }
        }

        [Test]
        public void ReplacementKeepsBothDisposalFailuresAndViewFailure()
        {
            var view = CreateView();
            try
            {
                view.Game.FailDispose = true;
                view.FailStop = true;
                var next = new FinishesOnFirstStep(60) { FailDispose = true };
                var error = Assert.Throws<AggregateException>(() => view.ReplaceLocal(next));
                Assert.AreEqual(3, error.InnerExceptions.Count);
                Assert.AreEqual("stop", error.InnerExceptions[2].Message);
                Assert.False(view.IsLocal);
            }
            finally { Object.DestroyImmediate(view.gameObject); }
        }

        [Test]
        public void DestructionPreservesBothClosingAndDisposalErrors()
        {
            var view = CreateView();
            Action closing = () => throw new InvalidOperationException("closing");
            view.Closing += closing;
            try
            {
                view.Game.FailDispose = true;
                var error = Assert.Throws<AggregateException>(view.DestroyForTest);
                Assert.AreEqual("closing", error.InnerExceptions[0].Message);
                Assert.AreEqual("dispose", error.InnerExceptions[1].Message);
                Assert.False(view.IsLocal);
            }
            finally
            {
                view.Closing -= closing;
                Object.DestroyImmediate(view.gameObject);
            }
        }

        [Test]
        public void PresentationFailuresDoNotInvalidateCommittedSimulationSteps()
        {
            using var host = new PlayHost<string, long>();
            host.Replace(() => new CounterSession());
            var view = CreateView();
            try
            {
                var error = new InvalidOperationException("presentation");
                view.OnPresent = () => throw error;
                Assert.AreSame(error, Assert.Throws<InvalidOperationException>(() => view.Pump(3d / 60)));
                Assert.AreSame(error, Assert.Throws<InvalidOperationException>(() => host.Pump(3d / 60, false, _ => throw error)));
                Assert.AreEqual(1, view.LocalRevision);
                Assert.AreEqual(1, host.Realtime.Current.Tick);
                Assert.False(host.IsFaulted);
                view.OnPresent = null;
                view.Pump(0);
                host.Pump(0, false);
                Assert.AreEqual(3, host.Realtime.Current.Tick);
                Assert.AreEqual(3, view.Game.Tick);
            }
            finally { Object.DestroyImmediate(view.gameObject); }
        }

        [Test]
        public void CaughtReplacementCleanupFailureEndsRemainingSteps()
        {
            using var host = new PlayHost<string, long>();
            host.Replace(() => new CounterSession { FailDispose = true });
            int calls = 0;
            host.Pump(1, false, _ =>
            {
                calls++;
                Assert.Throws<InvalidOperationException>(() => host.Replace(() => new CounterSession()));
            });
            Assert.AreEqual(1, calls);
            Assert.True(host.IsFaulted);
            Assert.Zero(host.Interpolation);
        }

        [Test]
        public void FirstEndListenerReplacingGameInvalidatesRemainingNotifications()
        {
            var view = new GameObject().AddComponent<CompletionTestView>();
            try
            {
                view.Game = new FinishesOnFirstStep(60);
                view.StartLocal();
                view.LocalEnded += () => view.ReplaceLocal(new FinishesOnFirstStep(60, false));
                view.LocalEnded += () => Assert.Fail("Old listener saw replacement");
                view.Pump(1);
                Assert.False(view.LocalFinished);
                Assert.Zero(view.LocalRevision);
            }
            finally { Object.DestroyImmediate(view.gameObject); }
        }

        [Test]
        public void TypedHostCanEndOrReplaceOnlyAfterTheStepHasCommitted()
        {
            using var host = new PlayHost<string, long>();
            host.Replace(() => new CounterSession());
            int callbacks = 0;
            host.Pump(1, false, _ =>
            {
                callbacks++;
                host.Replace(() => new CounterSession());
                Assert.Throws<InvalidOperationException>(() => host.Pump(1, false));
            });
            Assert.AreEqual(1, callbacks);
            Assert.Zero(host.Realtime.Current.Tick);
            host.Pump(1, false, _ => host.Dispose());
            Assert.IsNull(host.Realtime);
        }

        [Test]
        public void TypedHostPreservesPreparationAndCleanupFailures()
        {
            using var host = new PlayHost<string, long>();
            host.Replace(() => new CounterSession());
            var candidate = new CounterSession { FailCapture = true, FailDispose = true };
            var error = Assert.Throws<AggregateException>(() => host.Replace(() => candidate));
            Assert.AreEqual(2, error.InnerExceptions.Count);
            Assert.AreEqual("observe", error.InnerExceptions[0].Message);
            Assert.AreEqual("dispose", error.InnerExceptions[1].Message);
            host.Pump(1d / 60, false);
            Assert.AreEqual(1, host.Realtime.Current.Tick);
        }

        [Test]
        public void InvalidTimeCannotPoisonFutureFrames()
        {
            var view = CreateView();
            try
            {
                foreach (double invalid in new[] { -1, double.NaN, double.PositiveInfinity })
                { Assert.Throws<ArgumentOutOfRangeException>(() => view.Pump(invalid)); }
                view.Pump(1d / 60);
                Assert.AreEqual(1, view.Game.Tick);
            }
            finally { Object.DestroyImmediate(view.gameObject); }
        }

        [Test]
        public void CandidatePreparationAndDisposalErrorsRemainVisibleTogether()
        {
            var view = CreateView();
            try
            {
                var candidate = new FinishesOnFirstStep(60) { FailObserve = true, FailDispose = true };
                var error = Assert.Throws<AggregateException>(() => view.ReplaceLocal(candidate));
                Assert.AreEqual(2, error.InnerExceptions.Count);
                Assert.AreEqual("observe", error.InnerExceptions[0].Message);
                Assert.AreEqual("dispose", error.InnerExceptions[1].Message);
                view.Pump(1d / 60);
                Assert.AreEqual(1, view.Game.Tick);
            }
            finally { Object.DestroyImmediate(view.gameObject); }
        }

        private static CompletionTestView CreateView(int frequency = 60)
        {
            var view = new GameObject().AddComponent<CompletionTestView>();
            view.Game = new FinishesOnFirstStep(frequency, false);
            view.StartLocal();
            return view;
        }

        private sealed class CounterSession : IPlaySession<string, long>, IGameSimulation<string, long, long>
        {
            internal bool FailCapture;
            internal bool FailDispose;
            private readonly SimulationRuntime<string, long, long> _runtime;
            public SimulationTiming Timing { get; } = new SimulationTiming(60);
            public CounterSession() { _runtime = SimulationRuntime<string, long, long>.Create(() => this, 42, Timing); }
            public long Submit(string command) => _runtime.Submit(command);
            public TickResult<long> AdvanceTick() => _runtime.Advance();
            public Observation<long> CaptureObservation() => FailCapture ? throw new InvalidOperationException("observe") : _runtime.Capture();
            public CommandResult Execute(string command, DeterministicRandom random) => CommandResult.Accepted();
            public IReadOnlyList<GameEvent> Advance(StepContext context) => Array.Empty<GameEvent>();
            public long GetState() => 0;
            public long ExportState() => 0;
            public void Dispose() { if (FailDispose) { throw new InvalidOperationException("dispose"); } }
        }

        [TestCase("prepare")]
        [TestCase("release")]
        [TestCase("present")]
        public void FailedTakeoverHasOneOwnerAndCanRestart(string phase)
        {
            var owner = new GameObject();
            try
            {
                var view = owner.AddComponent<CompletionTestView>();
                var previous = view.Game = new FinishesOnFirstStep(0);
                view.StartLocal();
                var candidate = new FinishesOnFirstStep(0);
                view.Failure = phase;
                previous.FailDispose = phase == "release";
                Assert.Throws<System.InvalidOperationException>(() => view.ReplaceLocal(candidate));
                Assert.AreEqual(1, candidate.Releases);
                Assert.AreEqual(phase == "prepare", view.IsLocal);
                Assert.AreEqual(phase == "prepare" ? 0 : 1, previous.Releases);
                view.Failure = null;
                view.Game = new FinishesOnFirstStep(0);
                view.StartLocal();
                Assert.IsTrue(view.IsLocal);
                Assert.AreEqual(1, previous.Releases);
                Assert.AreEqual(1, candidate.Releases);
            }
            finally { Object.DestroyImmediate(owner); }
        }

        [TestCase(0)]
        [TestCase(20)]
        [TestCase(60)]
        public void StopsInputAndAdvancementAtTheWinningStep(int frequency)
        {
            var owner = new GameObject();
            try
            {
                var view = owner.AddComponent<CompletionTestView>();
                view.Game = new FinishesOnFirstStep(frequency);
                int completions = 0;
                view.LocalEnded += () => completions++;
                view.StartLocal();
                view.Click();
                view.Pump(frequency > 0 ? 2.1 / frequency : 0);
                view.Click();
                view.Pump(frequency > 0 ? 2.1 / frequency : 0);

                Assert.That(view.Game.Submitted, Is.EqualTo(1));
                Assert.That(view.Game.Tick, Is.EqualTo(1));
                Assert.That(view.Shown, Is.EqualTo(1));
                Assert.That(view.InputEnabled, Is.False);
                Assert.That(view.LocalFinished, Is.True);
                Assert.That(completions, Is.EqualTo(1));
                Assert.True(view.CanSaveLocal);
                view.Game.Pending = 1;
                Assert.IsFalse(view.TryPauseForLoad());
                Assert.IsFalse(view.TryCaptureSnapshot(null, out _));
                view.Game.Pending = 0;
                Assert.IsTrue(view.TryPauseForLoad());
                Assert.AreEqual(1, view.Game.Tick);
                view.EndLoad(view.LocalGeneration);
                Assert.IsFalse(view.InputEnabled);
            }
            finally { Object.DestroyImmediate(owner); }
        }
    }

    internal sealed class CompletionTestView : GameSessionView
    {
        internal FinishesOnFirstStep Game;
        internal string Failure;
        protected override void ConfigureLocal(IHostedGame game)
        {
            if (Failure == "prepare") { throw new System.InvalidOperationException(); }
        }
        internal int Shown;
        internal bool InputEnabled;
        public override IGameModule Module => null;
        protected override IHostedGame CreateLocalGame() => Game;
        internal void Click() => Submit(default);
        internal void Pump(double seconds) => AdvanceLocal(seconds);
        internal Action OnPresent;
        internal bool FailStop;
        internal void DestroyForTest() => OnDestroy();
        protected override void Present(JsonElement observation, JsonElement events)
        {
            if (Failure == "present") { throw new InvalidOperationException(); }
            Shown = observation.GetInt32();
            OnPresent?.Invoke();
        }
        protected override void SetPlaying(bool playing)
        {
            if (!playing && FailStop) { throw new InvalidOperationException("stop"); }
        }
        protected override void SetInputEnabled(bool enabled) => InputEnabled = enabled;
    }

    internal sealed class FinishesOnFirstStep : IHostedGame, IGameCompletion
    {
        private readonly bool _finish;
        internal bool FailAdvance;
        internal bool FailObserve;
        internal bool FailDispose;
        internal FinishesOnFirstStep(int frequency, bool finish = true)
        {
            Timing = new SimulationTiming(frequency);
            _finish = finish;
        }
        public SimulationTiming Timing { get; }
        public bool IsFinished => _finish && Tick > 0;
        public long Tick { get; private set; }
        public long Submitted { get; private set; }
        public long Processed => Tick;
        public ulong RandomState => 0;
        public int Pending { get; set; }
        public long Submit(JsonElement input) => ++Submitted;
        public JsonElement Advance()
        {
            if (FailAdvance) { throw new InvalidOperationException("advance"); }
            Tick++;
            return JsonData.Write(w =>
            {
                w.WriteStartObject();
                w.WriteStartArray("events");
                w.WriteEndArray();
                w.WriteEndObject();
            });
        }
        public JsonElement Observe() => FailObserve ? throw new InvalidOperationException("observe") : JsonData.Write(w => w.WriteNumberValue(Tick));
        public JsonElement CaptureGameState() => Observe();
        internal int Releases;
        public void Dispose()
        {
            Releases++;
            if (FailDispose) { throw new InvalidOperationException("dispose"); }
        }
    }
}
