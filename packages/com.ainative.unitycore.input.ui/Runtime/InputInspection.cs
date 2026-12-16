#if UNITY_EDITOR || DEVELOPMENT_BUILD || AINATIVE_ACCEPTANCE
#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Input;
using AiNative.Unity.Input;
using UnityEngine;
using UnityEngine.EventSystems;

namespace AiNative.UnityCore.Input.UI
{
    public sealed partial class GameInput
    {
        private static readonly List<GameInput> Active = new();
        public static IReadOnlyList<GameInput> Players => Active;
        public string Id => _preferenceKey;
        public Action<int>? ReleaseVirtual { get; set; }
        internal long SessionNumber;
        public Func<long?>? Tick { get; set; }
        public Func<string, bool>? Condition { get; set; }
        public string[] Conditions { get; set; } = Array.Empty<string>();
        public Func<InputFrame, bool, InputRecord>? Translate { get; set; }
        public string Digest { get; private set; } = "";
        public EventSystem Events { get; private set; } = null!;
        private int _width, _height;
        private bool _neutral;
        public InputHistory? History => Devices.Player.History;
        public string Layout => Application.unityVersion + "/" + Application.platform + "/InputSystem-" +
            UnityEngine.InputSystem.InputSystem.version;

        private void Inspect(EventSystem events, InputDocument document)
        {
            Events = events;
            Digest = Hash128.Compute(JsonUtility.ToJson(document)).ToString();
            Devices.Player.History = new InputHistory();
            _neutral = true;
            _width = Screen.width;
            _height = Screen.height;
            Active.Add(this);
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            UnityEngine.InputSystem.InputSystem.onAfterUpdate += ToggleHud;
#endif
#if UNITY_EDITOR || AINATIVE_ACCEPTANCE
            InputAgent.Attach(this);
#endif
        }

        private void MappingChanged(InputDocument effective)
        {
            Digest = Hash128.Compute(JsonUtility.ToJson(effective)).ToString();
            _neutral = false;
        }

        public void BeginRecording(int capacity = 262144, double seconds = 300)
        {
            if (capacity < 1 || capacity > 524288) { throw new ArgumentOutOfRangeException(nameof(capacity)); }
#if UNITY_EDITOR || AINATIVE_ACCEPTANCE
            if (Agent != null) { throw new InvalidOperationException("Stop the active Agent before resetting history."); }
#endif
            if (!Devices.Pointers.IsIdle || UI.Sensitive()) { throw new InvalidOperationException("Wait for gestures or text input to finish."); }
            Devices.Player.BeginRecording(new InputHistory(capacity, seconds));
            _width = Screen.width;
            _height = Screen.height;
            _neutral = true;
        }

        public void ConfigureHistory(int capacity = 32768, double seconds = 30)
        {
            if (capacity < 0 || capacity > 524288) { throw new ArgumentOutOfRangeException(nameof(capacity)); }
#if UNITY_EDITOR || AINATIVE_ACCEPTANCE
            if (capacity == 0 && Agent != null) { throw new InvalidOperationException("Stop the Agent first."); }
#endif
            InputHistory? previous = History;
            var history = capacity == 0 ? null : new InputHistory(capacity, seconds);
            if (history != null && previous != null) { history.Import(previous); }
            else { _neutral = false; }
            Devices.Player.History = history;
        }

        public InputRecording Export(string? commandReplay = null)
        {
            InputHistory history = History ?? throw new InvalidOperationException("History disabled");
            return new InputRecording { Configuration = Digest, Layout = Layout, Width = _width, Height = _height,
                Replay = commandReplay, Start = _neutral ? "Neutral" : "Unknown",
                Truncated = history.Incomplete || history.Dropped > 0, Records = history.Copy() };
        }

        public InputComparison VerifyActions(InputRecording tape)
        {
            using var isolated = new DeviceInput(LayoutFor(_profiles), Keys, listen: false);
            return InputReplay.Actions(tape, isolated.Player, Digest, Translate);
        }

        private void StopInspecting()
        {
#if UNITY_EDITOR || AINATIVE_ACCEPTANCE
            Agent?.Dispose();
#endif
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            RemoveHud();
#endif
            Active.Remove(this);
        }
    }
}
#endif
