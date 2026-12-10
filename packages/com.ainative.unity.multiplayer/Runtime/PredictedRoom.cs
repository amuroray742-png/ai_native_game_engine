#nullable enable
using System;
using System.Text.Json;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using AiNative.Hosting;

namespace AiNative.Unity.Multiplayer
{
    /// <summary>Opt-in fixed-step prediction for a generated game's normal JSON commands.
    /// Restore receives only this player's visible observation. Render reads Simulation.World
    /// while it exists, otherwise it draws the authoritative view from the session.</summary>
    public sealed class PredictedRoom<TWorld> : IDisposable where TWorld : class, IDisposable
    {
        private readonly JsonRoomSession _session;
        private readonly Func<JsonElement, TWorld> _restore;
        private sealed class LocalInput
        {
            internal LocalInput(long sequence, JsonElement command) { Sequence = sequence; Command = command.Clone(); }
            internal readonly long Sequence;
            internal readonly JsonElement Command;
            internal bool Sent;
        }

        private readonly Queue<LocalInput> _queue = new Queue<LocalInput>();
        private long _lastIssued;
        private bool _hasBaseline;

        public PredictedRoom(JsonRoomSession session, Func<JsonElement, TWorld> restoreVisibleWorld,
            Action<TWorld, JsonElement> applyGameCommand, Action<TWorld> step, int maximumLead = 24)
            : this(session, restoreVisibleWorld, applyGameCommand, step, maximumLead, null) { }

        /// <summary>Optionally limit all physics advances within one Unity render frame,
        /// including advances triggered by command receipts between Update calls.</summary>
        public PredictedRoom(JsonRoomSession session, Func<JsonElement, TWorld> restoreVisibleWorld,
            Action<TWorld, JsonElement> applyGameCommand, Action<TWorld> step, int maximumLead, int? maximumStepsPerFrame)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _restore = restoreVisibleWorld ?? throw new ArgumentNullException(nameof(restoreVisibleWorld));
            Simulation = maximumStepsPerFrame.HasValue
                ? new RealtimePrediction<TWorld, JsonElement>(applyGameCommand, step, maximumLead, false,
                    maximumStepsPerFrame.Value, () => UnityEngine.Time.frameCount)
                : new RealtimePrediction<TWorld, JsonElement>(applyGameCommand, step, maximumLead);
            session.FrameReceived += Frame;
            session.InputSent += Input;
            session.InputResult += Confirm;
            session.Cleared += Clear;
            session.Changed += SendNext;
        }

        public RealtimePrediction<TWorld, JsonElement> Simulation { get; }

        public bool CanSubmit => _hasBaseline && _session.Welcomed && _session.HasBaseline &&
            _session.Status == "Running" && _queue.Count < 16 && (_queue.Count > 0 || _session.CanAct);

        /// <summary>Predict at issue time; send in order as the gateway acknowledges each request.</summary>
        public UniTask SubmitAsync(JsonElement command)
        {
            if (!CanSubmit) { throw new InvalidOperationException("The prediction queue is unavailable."); }
            var input = new LocalInput(checked(Math.Max(_lastIssued, _session.LastRequestSequence) + 1), command);
            Simulation.Predict(input.Sequence, input.Command);
            _queue.Enqueue(input);
            _lastIssued = input.Sequence;
            SendNext();
            return UniTask.CompletedTask;
        }

        private void SendNext()
        {
            if (_queue.Count == 0 || !_session.CanAct) { return; }
            var next = _queue.Peek();
            if (next.Sent)
            {
                if (_session.LastError != null && _session.LastRequestSequence < next.Sequence) { Clear(); }
                return;
            }
            if (_session.LastRequestSequence + 1 != next.Sequence) { Clear(); return; }
            next.Sent = true;
            _session.SubmitAsync(next.Command).Forget();
        }

        private void Confirm(long sequence, bool accepted, long? tick)
        {
            Simulation.Confirm(sequence, accepted, tick);
            if (_queue.Count > 0 && _queue.Peek().Sequence == sequence)
            {
                _queue.Dequeue();
                if (_session.LastRequestSequence < sequence) { Clear(); }
            }
        }

        private void Frame(long tick, long processedRequest, JsonElement observation)
        {
            if (_session.Status != "Running") { Clear(); return; }
            var visible = observation.Clone();
            Simulation.Correct(tick, processedRequest, () => _restore(visible));
            _hasBaseline = true;
        }

        private void Input(long sequence, JsonElement command)
        {
            if (_queue.Count > 0 && _queue.Peek().Sequence == sequence) { return; }
            if (_hasBaseline)
            {
                _lastIssued = sequence;
                Simulation.Predict(sequence, command.Clone());
            }
        }

        private void Clear()
        {
            _hasBaseline = false;
            _queue.Clear();
            _lastIssued = 0;
            Simulation.Reset();
        }

        public void Dispose()
        {
            _session.FrameReceived -= Frame;
            _session.InputSent -= Input;
            _session.InputResult -= Confirm;
            _session.Cleared -= Clear;
            _session.Changed -= SendNext;
            Clear();
        }
    }
}
