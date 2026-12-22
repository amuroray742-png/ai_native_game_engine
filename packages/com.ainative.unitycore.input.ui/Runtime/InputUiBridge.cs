#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Input;
using AiNative.Unity.Input;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.UI;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace AiNative.UnityCore.Input.UI
{
    /// <summary>游戏持有一个 EventSystem。归属以按下时的 uGUI 命中为准，关闭界面不会把事件交回场景。</summary>
    public sealed class InputUiBridge : IDisposable
    {
        private DeviceInput _session;
        private readonly EventSystem _system;
        private readonly InputSystemUIInputModule _module;
        private readonly PointerEventData _probe;
        private readonly List<RaycastResult> _hits = new();
        private readonly List<InputActionReference> _references = new();
        private readonly BindingPaths _paths = new();
        internal void UpdatePaths(InputDocument effective) => _paths.Apply(effective);
        private readonly InputActionAsset _navigation;
        private IDisposable? _focus;
        private int _blocked;
        private bool _disposed;

        public InputUiBridge(EventSystem system, DeviceInput session, InputDocument document)
        {
            _session = session;
            _system = system;
            _probe = new PointerEventData(system);
            if (system.GetComponent<BaseInputModule>() != null)
            {
                throw new InvalidOperationException("Remove the previous input module before installing InputUiBridge.");
            }
            _module = system.gameObject.AddComponent<InputSystemUIInputModule>();
            _module.AssignDefaultActions();
            _navigation = ScriptableObject.CreateInstance<InputActionAsset>();
            var map = new InputActionMap("Navigation");
            _navigation.AddActionMap(map);
            foreach (ActionDefinition definition in document.Actions)
            {
                if (definition.Context != "UI" || definition.Id is not ("confirm" or "cancel" or "navigate")) { continue; }
                InputAction action = map.AddAction(definition.Id, definition.Id == "navigate"
                    ? InputActionType.PassThrough : InputActionType.Button);
                var groups = new HashSet<string>();
                foreach (BindingDefinition row in document.Bindings)
                {
                    if (row.ActionId != definition.Id || row.Device == "Virtual") { continue; }
                    if (string.IsNullOrEmpty(row.Group) || groups.Add(row.Group))
                    { _paths.Add(action, row, document.Bindings); }
                }
                _references.Add(InputActionReference.Create(action));
            }
            // 活跃的 EventSystem 会在赋值时立即启用动作。先完整构建，避免修改已启用的映射。
            foreach (InputActionReference reference in _references)
            {
                switch (reference.action.name)
                {
                    case "confirm": _module.submit = reference; break;
                    case "cancel": _module.cancel = reference; break;
                    case "navigate": _module.move = reference; break;
                }
            }
            _navigation.Enable();
            session.ResolveOwner = Owner;
            session.IsUiSubmit = IsUiSubmit;
            session.Sensitive = Sensitive;
        }

        internal void ReplaceDevices(DeviceInput next, InputDocument effective, InputDocument previous)
        {
            if (_blocked != 0 || Sensitive()) { throw new InvalidOperationException("Finish input before switching layout."); }
            try { UpdatePaths(effective); }
            catch { UpdatePaths(previous); throw; }
            next.ResolveOwner = Owner;
            next.IsUiSubmit = IsUiSubmit;
            next.Sensitive = Sensitive;
            _session = next;
        }

        public bool Sensitive()
        {
            GameObject selected = _system.currentSelectedGameObject;
            return _focus != null || (selected != null && selected.GetComponentInParent<InputField>() != null);
        }

        private bool IsUiSubmit(InputControl control)
        {
            GameObject target = _system.currentSelectedGameObject;
            if (!_system.sendNavigationEvents || target == null || !target.activeInHierarchy ||
                !ExecuteEvents.CanHandleEvent<ISubmitHandler>(target) ||
                (target.TryGetComponent(out Selectable selectable) && !selectable.IsInteractable())) { return false; }
            foreach (InputControl candidate in _module.submit.action.controls)
            {
                if (control == candidate) { return true; }
            }
            return false;
        }

        public GameObject? Hit(Vector2 position)
        {
            _probe.Reset();
            _probe.position = position;
            _hits.Clear();
            _system.RaycastAll(_probe, _hits);
            foreach (RaycastResult result in _hits)
            {
                if (result.module is GraphicRaycaster) { return result.gameObject; }
            }
            return null;
        }

        private string Owner(int id, Vector2 point)
        {
            GameObject? hit = Hit(point);
            if (hit == null) { return _blocked > 0 ? "Blocked" : "Scene"; }
            if (hit.GetComponentInParent<InputField>() != null) { return "Sensitive"; }
            ControlId marker = hit.GetComponentInParent<ControlId>();
            return marker == null ? "UI" : marker.Id;
        }

        public IDisposable Block(string owner, string context = "Gameplay", int priority = 10)
        {
            InputContext rule = _session.Player.SetContext(owner, context, priority, false);
            _blocked++;
            _session.Pointers.CancelAll(_session.SampleTime(), "Scene");
            return new BlockScope(this, rule);
        }

        private sealed class BlockScope : IDisposable
        {
            private readonly InputUiBridge _bridge;
            private InputContext? _rule;
            internal BlockScope(InputUiBridge bridge, InputContext rule)
            {
                _bridge = bridge;
                _rule = rule;
            }
            public void Dispose()
            {
                if (_rule == null) { return; }
                _rule.Dispose();
                _rule = null;
                _bridge._blocked--;
            }
        }

        public void TextFocus(bool focused)
        {
            if (focused) { _focus ??= Block("TextFocus", priority: 100); }
            else { _focus?.Dispose(); _focus = null; }
        }

        public void Dispose()
        {
            if (_disposed) { return; }
            _disposed = true;
            _focus?.Dispose();
            _session.ResolveOwner = null;
            _session.IsUiSubmit = null;
            _session.Sensitive = null;
            if (_module != null) { _module.enabled = false; Object.Destroy(_module); }
            _navigation.Disable();
            foreach (InputActionReference item in _references) { Object.Destroy(item); }
            Object.Destroy(_navigation);
        }
    }
}
