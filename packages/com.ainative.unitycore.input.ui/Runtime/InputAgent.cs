#if UNITY_EDITOR || AINATIVE_ACCEPTANCE
#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Input;
using AiNative.Unity.Input;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace AiNative.UnityCore.Input.UI
{
    [Serializable]
    public sealed class InputRequest
    {
        public long id, requestId;
        public string op = "", target = "", action = "", condition = "", phase = "", device = "", control = "";
        public int timeoutMs, count, pointer;
        public float[] value = Array.Empty<float>();
        public bool normalized;
    }

    [Serializable]
    public sealed class InputReply
    {
        public long id, tick;
        public bool ok, hasTick;
        public string stage = "", reason = "", data = "";
        public InputRecord[]? events;
    }

    [Serializable]
    internal sealed class InputBatch { public InputRequest[] operations = Array.Empty<InputRequest>(); }

    [Serializable]
    internal sealed class InputDescription
    {
        public InputDocument bindings = null!;
        public string[] conditions = Array.Empty<string>(), devices = Array.Empty<string>(), controls = Array.Empty<string>();
        public ObservedAction[] actions = Array.Empty<ObservedAction>();
    }

    [Serializable]
    internal struct ObservedAction
    {
        public string id, context, owner, mode;
        public string? blocker;
        public float x, y;
    }

    /// <summary>单个玩家的显式会话，等待宿主帧，绝不主动推进玩法。</summary>
    public sealed class InputAgent : IDisposable
    {
        private readonly GameInput _game;
        private readonly Queue<InputRequest> _requests = new();
        private readonly Queue<string> _replies = new();
        private readonly HashSet<InputActionKey> _claimed = new();
        private readonly VirtualDevices _virtual = new();
        private InputRequest? _active;
        private double _deadline, _lease;
        private long _target, _lastId;
        private readonly long _overflows, _session;
        private int _phase;
        private Button? _button;
        private Vector2 _position;
        private bool _clicked;
        public bool Closed { get; private set; }
        public bool Idle => _requests.Count == 0 && _active == null;
        public string CloseReason { get; private set; } = "";
        private DeviceInput Devices => _game.Devices;
        private PlayerInputState Player => Devices.Player;

        internal static void Attach(GameInput game)
        {
            string[] arguments = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(arguments, "-ainativeInputSession");
            if (index < 0 || index + 1 >= arguments.Length) { return; }
            InputAgent agent = game.EnableAgent();
            try { game.Events.GetComponent<InputAgentDriver>().Connect(arguments[index + 1]); }
            catch (Exception error)
            {
                agent.Close("TransportError");
                Debug.LogWarning("Input agent was not enabled: " + error.GetType().Name);
            }
        }

        internal InputAgent(GameInput game)
        {
            _game = game;
            _session = game.History!.Session = ++game.SessionNumber;
            _overflows = game.History.Overflows;
            _lease = Devices.SampleTime() + 30;
        }

        public void Send(string json)
        {
            if (Closed || json == null || json.Length > 65536) { throw new InvalidOperationException("Session unavailable"); }
            bool batch = json.TrimStart().StartsWith("[", StringComparison.Ordinal);
            var requests = batch ? JsonUtility.FromJson<InputBatch>("{\"operations\":" + json + "}").operations :
                new[] { JsonUtility.FromJson<InputRequest>(json) };
            if (requests == null || requests.Length == 0 || requests.Length + _requests.Count + _replies.Count > 256)
            { throw new ArgumentException("InvalidBatch"); }
            long id = _lastId;
            foreach (InputRequest r in requests)
            {
                if (r == null || r.id <= id || string.IsNullOrWhiteSpace(r.op) || r.timeoutMs < 0 || r.timeoutMs > 60000)
                { throw new ArgumentException("InvalidRequest"); }
                id = r.id;
            }
            _lastId = id;
            foreach (InputRequest r in requests) { _requests.Enqueue(r); }
        }

        public bool Receive(out string json)
        {
            if (_replies.Count > 0) { json = _replies.Dequeue(); return true; }
            json = "";
            return false;
        }

        internal void Advance()
        {
            if (Closed) { return; }
            if (Devices.IsDisposed || _game.History == null) { Close("Unavailable"); return; }
            if (Idle)
            {
                if (Devices.SampleTime() > _lease) { Close("LeaseExpired"); }
                return;
            }
            if (_active == null)
            {
                _active = _requests.Dequeue();
                _phase = 0;
                _deadline = Devices.SampleTime() + (_active.timeoutMs == 0 ? 5 : _active.timeoutMs / 1000d);
                _game.History.Request = _active.id;
                _game.History.Add(new InputRecord { Stage = InputStage.Request, Time = Devices.Now });
            }
            if (Devices.SampleTime() > _deadline) { Close("Timeout"); return; }
            if (_game.History.Overflows != _overflows)
            { Close("Overflow"); return; }
            try { Execute(_active); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or OverflowException)
            { Close("InvalidOperation"); }
        }

        private void Execute(InputRequest r)
        {
            switch (r.op)
            {
                case "describe": case "observe": Reply("Observed", data: Describe()); break;
                case "trace": Reply("Observed", events: _game.History!.Copy(r.requestId, _session)); break;
                case "waitFor": case "assert":
                    if (Array.IndexOf(_game.Conditions, r.condition) < 0) { Close("UnknownCondition"); }
                    else if (_game.Condition?.Invoke(r.condition) == true) { Reply("Observed"); }
                    else if (r.op == "assert") { Close("AssertionFailed"); }
                    break;
                case "waitTicks":
                    if (r.count < 0) { Close("InvalidCount"); return; }
                    long? tick = _game.Tick?.Invoke();
                    if (!tick.HasValue) { return; }
                    if (_phase++ == 0) { _target = checked(tick.Value + r.count); }
                    if (tick >= _target) { Reply("Observed"); }
                    break;
                case "set": case "tap": case "release": Inject(r); break;
                case "click": Click(r); break;
                case "touch": case "device": Device(r); break;
                case "close": Reply("Released"); Close("Disconnected"); break;
                default: Close("UnknownOperation"); break;
            }
        }

        private void Inject(InputRequest r)
        {
            InputActionKey? key = null;
            foreach (InputActionKey item in _game.Keys) { if (item.Id == r.action) { key = item; break; } }
            if (key == null) { Close("UnknownAction"); return; }
            if (r.op == "release") { Release(key); Reply("Released"); return; }
            if (_phase++ != 0)
            {
                bool processed = false;
                foreach (InputRecord e in _game.History!.Copy(r.id, _session))
                {
                    if (e.Stage != InputStage.Action || e.Action != key.Id || e.Source != InputSource.Test) { continue; }
                    if (e.Change == InputChange.Blocked || e.Change == InputChange.Overflow)
                    { Close(e.Detail ?? "Denied"); return; }
                    processed = true;
                }
                if (processed) { Reply("Processed"); }
                return;
            }
            if (Player.Blocker(key) is string reason) { Close(reason); return; }
            if (_game.UI.Sensitive() || (!_claimed.Contains(key) && Player.Owner(key) != InputSource.Human))
            { Close("Denied"); return; }
            if (_claimed.Add(key)) { Player.SetControl(InputSource.Test, ControlMode.Exclusive, key); }
            var source = Devices.Source(key, InputSource.Test);
            double time = Devices.SampleTime();
            bool ok;
            if (r.op == "tap" && key is ButtonAction) { ok = source.Set(true, time) && source.Set(false, time); }
            else if (r.op == "set" && r.value?.Length == 2 && key is VectorAction)
            { ok = source.Set(new System.Numerics.Vector2(r.value[0], r.value[1]), time); }
            else if (r.op == "set" && r.value?.Length == 1 && key is AxisAction)
            { ok = source.Set(r.value[0], time); }
            else if (r.op == "set" && r.value?.Length == 1 && key is ButtonAction)
            { ok = source.Set(r.value[0] != 0, time); }
            else { Close("InvalidValue"); return; }
            if (!ok) { Close("Denied"); }
        }

        private bool Locate(InputRequest r, out Vector2 point)
        {
            point = default;
            if (string.IsNullOrEmpty(r.target))
            {
                if (r.value?.Length != 2) { Close("MissingPosition"); return false; }
                point = new Vector2(r.value[0], r.value[1]);
                if (r.normalized) { point = Vector2.Scale(point, new Vector2(Screen.width, Screen.height)); }
            }
            else
            {
                ControlId? marker = null;
                foreach (ControlId item in Object.FindObjectsByType<ControlId>(FindObjectsSortMode.None))
                {
                    if (item.Id != r.target) { continue; }
                    if (marker != null) { Close("AmbiguousTarget"); return false; }
                    marker = item;
                }
                if (marker == null || marker.transform is not RectTransform rect) { Close("MissingTarget"); return false; }
                Vector2 offset = r.value?.Length == 2 ? new Vector2(r.value[0], r.value[1]) : Vector2.zero;
                Vector2 local = rect.rect.center + Vector2.Scale(rect.rect.size, offset);
                Canvas canvas = marker.GetComponentInParent<Canvas>();
                point = RectTransformUtility.WorldToScreenPoint(canvas.renderMode == RenderMode.ScreenSpaceOverlay ?
                    null : canvas.worldCamera, rect.TransformPoint(local));
                GameObject? hit = _game.UI.Hit(point);
                if (hit == null || hit.GetComponentInParent<ControlId>() != marker)
                { Close("Occluded"); return false; }
            }
            if (!(point.x >= 0 && point.x < Screen.width && point.y >= 0 && point.y < Screen.height))
            { Close("OutsideScreen"); return false; }
            if (_game.UI.Hit(point)?.GetComponentInParent<InputField>() != null)
            { Close("Sensitive"); return false; }
            return true;
        }

        private void Click(InputRequest r)
        {
            if (_phase == 0)
            {
                if (!Locate(r, out _position)) { return; }
                GameObject? hit = _game.UI.Hit(_position);
                _button = hit == null ? null : hit.GetComponentInParent<Button>();
                if (_button == null || !_button.IsInteractable()) { Close("NotInteractable"); return; }
                _clicked = false;
                _button.onClick.AddListener(Clicked);
            }
            if (_phase < 2)
            {
                _virtual.Queue(new InputRecord { Stage = InputStage.Device, Action = "Touchscreen", Contact = 99, X = _position.x, Y = _position.y,
                    Phase = _phase++ == 0 ? ContactPhase.Down : ContactPhase.Up });
            }
            else if (_clicked) { Reply("Clicked"); }
            else { Close("ClickNotDelivered"); }
        }

        private void Clicked() => _clicked = true;

        private void Device(InputRequest r)
        {
            if (_phase++ != 0) { Reply("Delivered"); return; }
            if (_game.UI.Sensitive()) { Close("Sensitive"); return; }
            var e = new InputRecord { Stage = InputStage.Device, Action = r.device, Binding = r.control };
            if (r.op == "touch")
            {
                if (r.pointer < 1 || !Enum.TryParse(r.phase, true, out ContactPhase phase) ||
                    !Enum.IsDefined(typeof(ContactPhase), phase)) { Close("InvalidContact"); return; }
                if (!Locate(r, out Vector2 point)) { return; }
                e.Action = "Touchscreen";
                e.Contact = r.pointer;
                e.Phase = phase;
                e.X = point.x;
                e.Y = point.y;
            }
            else
            {
                if (r.device is not ("Keyboard" or "Gamepad") || r.value == null || r.value.Length is < 1 or > 2)
                { Close("InvalidDevice"); return; }
                e.X = r.value[0];
                e.Y = r.value.Length == 2 ? r.value[1] : 0;
            }
            _virtual.Queue(e);
        }

        private string Describe()
        {
            var devices = new List<string>();
            foreach (InputDevice device in InputSystem.devices) { devices.Add(device.layout); }
            var controls = new List<string>();
            foreach (ControlId item in Object.FindObjectsByType<ControlId>(FindObjectsSortMode.None)) { controls.Add(item.Id); }
            var actions = new List<ObservedAction>();
            foreach (InputActionKey key in _game.Keys)
            {
                var value = Player.Value(key);
                actions.Add(new ObservedAction { id = key.Id, context = Player.Context(key),
                    owner = Player.Owner(key).ToString(), mode = Player.Control(key).ToString(),
                    blocker = Player.Blocker(key), x = value.X, y = value.Y });
            }
            return JsonUtility.ToJson(new InputDescription { devices = devices.ToArray(), bindings = _game.Profiles.Effective,
                conditions = _game.Conditions, controls = controls.ToArray(), actions = actions.ToArray() });
        }

        private void Reply(string stage, string reason = "", string data = "", InputRecord[]? events = null)
        {
            long? tick = _game.Tick?.Invoke();
            _replies.Enqueue(JsonUtility.ToJson(new InputReply { id = _active!.id, ok = reason.Length == 0,
                reason = reason, stage = stage, data = data, events = events, hasTick = tick.HasValue, tick = tick ?? 0 }));
            if (_button != null) { _button.onClick.RemoveListener(Clicked); }
            _button = null;
            _active = null;
            _lease = Devices.SampleTime() + 30;
            if (_game.History != null) { _game.History.Request = 0; }
        }

        private void Release(InputActionKey key)
        {
            if (_claimed.Remove(key) && Player.Owner(key) == InputSource.Test)
            { Player.SetControl(InputSource.Human, ControlMode.Human, key); }
        }

        public void Close(string reason)
        {
            if (Closed) { return; }
            Closed = true;
            CloseReason = reason;
            if (_active != null) { Reply("Failed", reason); }
            _requests.Clear();
            if (!Devices.IsDisposed)
            {
                foreach (InputActionKey key in _game.Keys) { Release(key); }
            }
            if (_game.History != null) { _game.History.Session = 0; }
            if (!Devices.IsDisposed) { _virtual.ReleasePointer = _game.ReleaseVirtual; }
            _virtual.Dispose();
            _game.Agent = null;
        }

        public void Dispose() => Close("Disconnected");
    }
}
#endif
