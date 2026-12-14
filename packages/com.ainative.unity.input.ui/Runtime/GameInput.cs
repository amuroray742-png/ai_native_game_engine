#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Input;
using UnityEngine;
using UnityEngine.EventSystems;

namespace AiNative.Unity.Input.UI
{
    /// <summary>示例游戏的客户端装配。配置与个人偏好分开加载，游戏显式持有和释放。</summary>
    public sealed partial class GameInput : IDisposable
    {
        private readonly string _preferenceKey;
        public IReadOnlyList<InputActionKey> Keys { get; }
        public InputProfiles Profiles { get; }
        public DeviceInput Devices { get; }
        public InputUiBridge UI { get; }

        public GameInput(EventSystem events, IReadOnlyList<InputActionKey> keys, string gameId)
        {
            Keys = keys;
            _preferenceKey = gameId + ".input.v1";
            var resource = Resources.Load<TextAsset>("AiNativeInput");
            if (resource == null) { throw new InvalidOperationException("Run the game's input preparation first."); }
            Profiles = new InputProfiles(JsonUtility.FromJson<InputDocument>(resource.text));
            if (PlayerPrefs.HasKey(_preferenceKey))
            {
                try
                {
                    var preferences = JsonUtility.FromJson<InputPreferences>(PlayerPrefs.GetString(_preferenceKey));
                    if (preferences == null) { throw new FormatException("Empty profile."); }
                    Profiles.Load(preferences);
                }
                catch (Exception error) when (error is FormatException or ArgumentException)
                {
                    Debug.LogWarning("Using default bindings. Saved profile was retained: " + error.Message);
                }
            }
            InputDocument effective = Profiles.Effective;
            Devices = new DeviceInput(effective, keys);
            try
            {
                UI = new InputUiBridge(events, Devices, effective);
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

        public void SavePreferences()
        {
            PlayerPrefs.SetString(_preferenceKey, JsonUtility.ToJson(Profiles.Save()));
            PlayerPrefs.Save();
        }

        public void Dispose()
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD || AINATIVE_ACCEPTANCE
            StopInspecting();
#endif
            UI.Dispose();
            Devices.Dispose();
        }
    }
}
