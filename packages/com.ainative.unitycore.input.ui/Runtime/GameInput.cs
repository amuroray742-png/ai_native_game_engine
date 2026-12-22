#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AiNative.Input;
using AiNative.Unity.Input;
using UnityEngine;
using UnityEngine.EventSystems;

namespace AiNative.UnityCore.Input.UI
{
    /// <summary>示例游戏的客户端装配。配置与个人偏好分开加载，游戏显式持有和释放。</summary>
    public sealed partial class GameInput : IDisposable
    {
        private readonly string _preferenceKey;
        private bool _disposed;
        public IReadOnlyList<InputActionKey> Keys { get; }
        private InputProfiles _profiles;
        public event Action? BindingsChanged;
        public InputProfiles Profiles => _profiles.Copy();
        public DeviceInput Devices { get; private set; }
        public InputUiBridge UI { get; }

        /// <summary>档案标识由游戏提供。省略时继续使用本机游戏偏好，切换档案须释放旧实例。</summary>
        public GameInput(EventSystem events, IReadOnlyList<InputActionKey> keys, string gameId, string? profileId = null)
        {
            Keys = keys;
            if (profileId != null && string.IsNullOrWhiteSpace(profileId))
            {
                throw new ArgumentException("Profile ID cannot be empty.", nameof(profileId));
            }
            _preferenceKey = profileId == null ? gameId + ".input.v1" :
                $"AiNative.Input.Profile.{gameId.Length}.{gameId}.{profileId}.v1";
            var resource = Resources.Load<TextAsset>("AiNativeInput");
            if (resource == null) { throw new InvalidOperationException("Run the game's input preparation first."); }
            _profiles = new InputProfiles(JsonUtility.FromJson<InputDocument>(resource.text));
            if (!TryReadLegacy(out var legacy)) { Debug.LogWarning("Invalid saved bindings retained for retry."); }
            else if (legacy != null) { _profiles.Load(legacy); }
            InputDocument effective = _profiles.Effective;
            InputDocument layout = LayoutFor(_profiles);
            Devices = new DeviceInput(layout, keys);
            try
            {
                UI = new InputUiBridge(events, Devices, layout);
                if (_profiles.Save().Overrides.Length != 0) { SetPaths(effective); }
#if UNITY_EDITOR || DEVELOPMENT_BUILD || AINATIVE_ACCEPTANCE
                Inspect(events, effective);
#endif
            }
            catch
            {
                UI?.Dispose();
                Devices.Dispose();
                throw;
            }
        }

        // false = invalid, true with null = absent. Never mark a fallback as imported.
        public bool TryReadLegacy(out InputPreferences? value)
        {
            value = null;
            if (!PlayerPrefs.HasKey(_preferenceKey)) { return true; }
            try
            {
                var saved = JsonUtility.FromJson<InputPreferences>(PlayerPrefs.GetString(_preferenceKey));
                if (saved == null) { return false; }
                var candidate = Profiles;
                candidate.Load(saved);
                if (saved.Overrides.Any(o => candidate.Issue(o.BindingId) != null)) { return false; }
                value = saved;
                return true;
            }
            catch (Exception error) when (error is FormatException or ArgumentException or InvalidOperationException)
            { return false; }
        }

        // 物理按键保留全部槽位。手势、指针与虚拟控件按启动时的有效配置装配。
        private static InputDocument LayoutFor(InputProfiles profiles)
        {
            InputDocument document = profiles.Defaults;
            var active = profiles.Effective.Bindings.ToDictionary(b => b.BindingId);
            document.Bindings = document.Bindings.Where(b => Editable(document, b) || active.ContainsKey(b.BindingId))
                .Select(b => Editable(document, b) ? b : active[b.BindingId]).ToArray();
            return document;
        }

        public static bool Editable(InputDocument document, BindingDefinition row) =>
            row.Device is "Keyboard" or "Gamepad" or "Mouse" &&
            document.Actions.Single(a => a.Id == row.ActionId).Kind != "Pointer";

        public void ValidateEdit(InputProfiles candidate)
        {
            if (RequiresRebuild(candidate))
            { throw new InvalidOperationException("Layout changes require a profile switch."); }
        }

        private bool RequiresRebuild(InputProfiles candidate)
        {
            InputDocument before = LayoutFor(_profiles);
            InputDocument after = LayoutFor(candidate);
            after.Version = before.Version;
            after.Parameters = before.Parameters;
            for (int i = 0; i < after.Bindings.Length && i < before.Bindings.Length; i++)
            {
                if (Editable(before, before.Bindings[i])) { after.Bindings[i].Control = before.Bindings[i].Control; }
            }
            return JsonUtility.ToJson(before) != JsonUtility.ToJson(after);
        }

        // Profile changes occur at an idle menu. Prepare device paths before releasing the previous layout.
        public void InstallProfile(InputProfiles candidate)
        {
            if (_disposed) { throw new ObjectDisposedException(nameof(GameInput)); }
            if (!RequiresRebuild(candidate)) { ApplyEdit(candidate); return; }
            var next = candidate.Copy();
            var replacement = new DeviceInput(LayoutFor(next), Keys);
            try
            {
                replacement.UpdatePaths(next.Effective);
                UI.ReplaceDevices(replacement, next.Effective, _profiles.Effective);
            }
            catch { replacement.Dispose(); throw; }
            var previous = Devices;
            Devices = replacement;
            previous.Dispose();
            Installed(next, next.Effective);
        }

        public void ApplyEdit(InputProfiles candidate)
        {
            if (_disposed) { throw new ObjectDisposedException(nameof(GameInput)); }
            ValidateEdit(candidate);
            InputProfiles next = candidate.Copy();
            InputDocument effective = next.Effective;
            try { SetPaths(effective); }
            catch
            {
                SetPaths(_profiles.Effective);
                throw;
            }
            Installed(next, effective);
        }

        private void Installed(InputProfiles next, InputDocument effective)
        {
            _profiles = next;
#if UNITY_EDITOR || DEVELOPMENT_BUILD || AINATIVE_ACCEPTANCE
            MappingChanged(effective);
#endif
            if (BindingsChanged == null) { return; }
            foreach (Action callback in BindingsChanged.GetInvocationList())
            {
                if (_disposed) { break; }
                try { callback(); }
                catch (Exception error) { Debug.LogException(error); }
            }
        }

        private void SetPaths(InputDocument effective)
        {
            UI.UpdatePaths(effective);
            Devices.UpdatePaths(effective);
        }

        public Func<InputPreferences, Task<bool>>? RememberBindings { get; set; }

        public Task<bool> SavePreferences()
        {
            if (_disposed) { throw new ObjectDisposedException(nameof(GameInput)); }
            if (RememberBindings != null)
            {
                return RememberBindings(_profiles.Save());
            }
            PlayerPrefs.SetString(_preferenceKey, JsonUtility.ToJson(_profiles.Save()));
            PlayerPrefs.Save();
            return Task.FromResult(true);
        }

        public void Dispose()
        {
            if (_disposed) { return; }
            _disposed = true;
            RememberBindings = null;
#if UNITY_EDITOR || DEVELOPMENT_BUILD || AINATIVE_ACCEPTANCE
            StopInspecting();
#endif
            BindingsChanged = null;
            UI.Dispose();
            Devices.Dispose();
        }
    }
}
