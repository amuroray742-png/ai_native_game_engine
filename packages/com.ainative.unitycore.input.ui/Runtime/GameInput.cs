#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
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
        public DeviceInput Devices { get; }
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
            if (PlayerPrefs.HasKey(_preferenceKey))
            {
                try
                {
                    var preferences = JsonUtility.FromJson<InputPreferences>(PlayerPrefs.GetString(_preferenceKey));
                    if (preferences == null) { throw new FormatException("Empty profile."); }
                    _profiles.Load(preferences);
                }
                catch (Exception error) when (error is FormatException or ArgumentException)
                {
                    Debug.LogWarning("Using default bindings. Saved profile was retained: " + error.Message);
                }
            }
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
            InputDocument before = LayoutFor(_profiles);
            InputDocument after = LayoutFor(candidate);
            after.Version = before.Version;
            after.Parameters = before.Parameters;
            for (int i = 0; i < after.Bindings.Length && i < before.Bindings.Length; i++)
            {
                if (Editable(before, before.Bindings[i])) { after.Bindings[i].Control = before.Bindings[i].Control; }
            }
            if (JsonUtility.ToJson(before) != JsonUtility.ToJson(after))
            { throw new InvalidOperationException("Only physical controls and device parameters support live editing. Restart for layout changes."); }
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

        public Action<InputPreferences>? RememberBindings { get; set; }

        public void SavePreferences()
        {
            if (_disposed) { throw new ObjectDisposedException(nameof(GameInput)); }
            if (RememberBindings != null)
            {
                RememberBindings(_profiles.Save());
                return;
            }
            PlayerPrefs.SetString(_preferenceKey, JsonUtility.ToJson(_profiles.Save()));
            PlayerPrefs.Save();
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
