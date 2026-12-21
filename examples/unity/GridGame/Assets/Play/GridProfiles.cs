#nullable enable
using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using AiNative.Input;
using AiNative.Save;
using AiNative.UnityCore.Save;
using UnityEngine;

namespace AiNative.Examples.GridGame.Play
{
    public sealed partial class GridUiApplication
    {
        private static readonly SaveModule<string> Locale = Text("language");
        private static readonly SaveModule<string> Bindings = Text("bindings");
        private static readonly SaveModule<string> Imported = Text("imported");
        private string _originalLanguage = "";
        private InputPreferences _originalBindings = new InputPreferences();
        private static readonly SavePoint Settings = new SavePoint("settings", "preferences");
        internal static readonly SaveModule<byte[]> Turn = new SaveModule<byte[]>("turn", 1, SaveScope.Point,
            bytes => bytes, bytes => bytes, bytes => bytes.Length > 0);
        private static readonly SaveRegistry Registry = new SaveRegistry(Turn, Locale, Bindings, Imported);
        private static string SaveDirectory
        {
            get
            {
#if UNITY_EDITOR
                if (Array.IndexOf(Environment.GetCommandLineArgs(), "-runTests") >= 0) { return "grid-game-tests"; }
#endif
#if AINATIVE_ACCEPTANCE
                return "grid-game-acceptance";
#else
                return "grid-game";
#endif
            }
        }

        private readonly SaveService _saves = new SaveService(SaveDirectory);
        private Task _preferenceWrite = Task.CompletedTask;
        internal ProfileSession? Player => _saves.Current;
#if AINATIVE_ACCEPTANCE
        private const string PreferenceId = "GridGame.Acceptance";
        private static bool LanguageProbe => Array.IndexOf(Environment.GetCommandLineArgs(), "-languageProbe") >= 0;
#else
        private const string PreferenceId = "GridGame";
        private static bool LanguageProbe => false;
#endif
        private bool _switchingPlayer;

        private static SaveModule<string> Text(string id) => new SaveModule<string>(id, 1, SaveScope.Preference,
            Encoding.UTF8.GetBytes, Encoding.UTF8.GetString, s => !string.IsNullOrEmpty(s));

        private bool InMatchOrNavigating => _current != null || _windowOwner is GridRemotePanel ||
            (_navigation != null && !_navigation.isDone);

        public async Task<SaveStatus> SwitchPlayerAsync(string id)
        {
            if (_switchingPlayer) { return SaveStatus.Busy; }
            if (Player?.Image.ProfileId == id) { return SaveStatus.Success; }
            if (Player != null && InMatchOrNavigating) { return SaveStatus.Busy; }
            _switchingPlayer = true;
            try
            {
                await _preferenceWrite;
                if (this == null || !isActiveAndEnabled) { return SaveStatus.Closed; }
                if (Player != null && InMatchOrNavigating) { return SaveStatus.Busy; }
                return await OpenPlayerAsync(id);
            }
            finally { _switchingPlayer = false; }
        }

        private async Task<SaveStatus> OpenPlayerAsync(string id)
        {
            string language = Language.Languages[0];
            InputProfiles next = Controls.Profiles;
            next.Load(new InputPreferences());
            bool imported = false;
            bool Validate(ProfileSession profile)
            {
                if (this == null || !isActiveAndEnabled || (Player != null && InMatchOrNavigating)) { return false; }
                bool first = !profile.Image.Blocks.ContainsKey(Imported.Key(Settings));
                if (first && id == "default")
                {
                    language = _originalLanguage;
                    next.Load(_originalBindings);
                }
                bool hasLanguage = profile.Image.Blocks.ContainsKey(Locale.Key(Settings));
                bool hasBindings = profile.Image.Blocks.ContainsKey(Bindings.Key(Settings));
                if (hasLanguage) { language = profile.Read(Settings, Locale); }
                if (!Language.Languages.Contains(language)) { return false; }
                if (hasBindings)
                {
                    next.Load(JsonUtility.FromJson<InputPreferences>(profile.Read(Settings, Bindings)));
                }
                Controls.ValidateEdit(next);
                imported = !first && hasBindings && hasLanguage;
                return true;
            }

            SaveStatus status = await _saves.OpenAsync(id, Registry, validate: Validate);
            if (status != SaveStatus.Success || Player == null) { return status; }
            if (!Language.Select(language)) { return SaveStatus.Incompatible; }
            if (JsonUtility.ToJson(Controls.Profiles.Save()) != JsonUtility.ToJson(next.Save()))
            {
                Controls.ApplyEdit(next);
            }
            // 旧窗口可能仍持有之前的回调。只允许写入创建回调时的会话。
            ProfileSession owner = Player;
            Language.RememberLanguage = value => QueuePreferences(owner, value, Controls.Profiles.Save());
            Controls.RememberBindings = prefs => QueuePreferences(owner, Language.Current, prefs);
            if (!imported)
            {
                QueuePreferences(owner, language, next.Save());
                await _preferenceWrite;
            }
            return Player?.LastStatus ?? SaveStatus.Success;
        }

        private void QueuePreferences(ProfileSession owner, string language, InputPreferences input)
        {
            if (owner != Player) { return; }
            _preferenceWrite = WritePreferences(_preferenceWrite, owner, language, JsonUtility.ToJson(input));
        }

        private async Task WritePreferences(Task previous, ProfileSession session, string language, string input)
        {
            await previous;
            if (session != Player) { return; }
            SaveChange change = session.Begin(Settings).Set(Locale, language).Set(Bindings, input).Set(Imported, "1");
            SaveResult result = await session.CommitAsync(change);
            if (result.Status == SaveStatus.OutcomeUnknown) { result = await session.ResolveCommitAsync(result.CommitId); }
            if (!result.Succeeded) { Debug.LogWarning("Grid preferences: " + result.Status); }
        }
    }
}
