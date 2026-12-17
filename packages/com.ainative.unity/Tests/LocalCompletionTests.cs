using System.Text.Json;
using AiNative.Core;
using AiNative.Hosting;
using NUnit.Framework;
using UnityEngine;

namespace AiNative.Unity.Tests
{
    public sealed class LocalCompletionTests
    {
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
                previous.FailRelease = phase == "release";
                Assert.Throws<System.InvalidOperationException>(() => view.ReplaceLocal(candidate));
                candidate.Dispose();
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
        protected override void Present(JsonElement observation, JsonElement events)
        {
            if (Failure == "present") { throw new System.InvalidOperationException(); }
            Shown = observation.GetInt32();
        }
        protected override void SetPlaying(bool playing) { }
        protected override void SetInputEnabled(bool enabled) => InputEnabled = enabled;
    }

    internal sealed class FinishesOnFirstStep : IHostedGame, IGameCompletion
    {
        internal FinishesOnFirstStep(int frequency) { Timing = new SimulationTiming(frequency); }
        public SimulationTiming Timing { get; }
        public bool IsFinished => Tick > 0;
        public long Tick { get; private set; }
        public long Submitted { get; private set; }
        public long Processed => Tick;
        public ulong RandomState => 0;
        public int Pending { get; set; }
        public long Submit(JsonElement input) => ++Submitted;
        public JsonElement Advance()
        {
            Tick++;
            return JsonData.Write(w =>
            {
                w.WriteStartObject();
                w.WriteStartArray("events");
                w.WriteEndArray();
                w.WriteEndObject();
            });
        }
        public JsonElement Observe() => JsonData.Write(w => w.WriteNumberValue(Tick));
        public JsonElement CaptureGameState() => Observe();
        internal bool FailRelease;
        internal int Releases;
        public void Dispose()
        {
            Releases++;
            if (FailRelease) { throw new System.InvalidOperationException(); }
        }
    }
}
