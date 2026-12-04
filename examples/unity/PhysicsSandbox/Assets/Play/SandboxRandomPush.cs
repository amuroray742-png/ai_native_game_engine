#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Physics;
using UnityEngine;
using UnityEngine.UI;
using NVector = System.Numerics.Vector3;

namespace AiNative.Examples.PhysicsPlay
{
    internal sealed class SandboxRandomPush
    {
        private readonly InputField _target;
        private readonly Button _once, _toggle;
        private readonly Text _label;
        private readonly Func<IReadOnlyList<ObservedBody>> _bodies;
        private readonly Func<bool> _canPush;
        private readonly Action<ulong, NVector> _push;
        private double? _due;
        internal bool Enabled { get; private set; }

        internal SandboxRandomPush(InputField target, Button once, Button toggle,
            Func<IReadOnlyList<ObservedBody>> bodies, Func<bool> canPush, Action<ulong, NVector> push)
        {
            _target = target;
            _once = once;
            _toggle = toggle;
            _label = toggle.GetComponentInChildren<Text>(true);
            _bodies = bodies;
            _canPush = canPush;
            _push = push;
        }

        private bool TryTarget(out ulong id)
        {
            if (!ulong.TryParse(_target.text, out id)) { return false; }
            var bodies = _bodies();
            for (int i = 0; i < bodies.Count; i++)
            {
                if (bodies[i].Id == id) { return bodies[i].Dynamic; }
            }
            return false;
        }

        internal void Once()
        {
            if (_canPush() && TryTarget(out ulong id)) { Push(id); }
        }

        internal void Toggle()
        {
            if (Enabled) { Stop(); return; }
            if (!_canPush() || !TryTarget(out ulong id)) { return; }
            Enabled = true;
            _label.text = "停止自动推";
            ScheduleNext();
            Push(id);
        }

        internal void Stop()
        {
            Enabled = false;
            _due = null;
            _label.text = "自动随机推";
        }

        internal void Wait() => _due = null;

        internal void Update()
        {
            bool valid = TryTarget(out ulong id);
            bool ready = valid && _canPush();
            _once.interactable = ready;
            _toggle.interactable = ready || Enabled;
            if (!Enabled) { return; }
            // A partly typed ID may be empty or identify a different body.
            if (_target.isFocused) { _due = null; return; }
            if (!valid) { Stop(); return; }
            if (!ready) { _due = null; return; }
            if (!_due.HasValue) { ScheduleNext(); return; }
            if (Time.unscaledTimeAsDouble < _due.Value) { return; }
            ScheduleNext();
            Push(id);
        }

        private void ScheduleNext() => _due = Time.unscaledTimeAsDouble + UnityEngine.Random.Range(.2f, .8f);

        private void Push(ulong id)
        {
            float angle = UnityEngine.Random.Range(0f, 2f * Mathf.PI);
            _push(id, new NVector(Mathf.Cos(angle), 0, Mathf.Sin(angle)));
        }
    }
}
