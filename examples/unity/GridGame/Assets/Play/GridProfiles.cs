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
        private readonly SaveService _saves = new SaveService(
            Array.IndexOf(Environment.GetCommandLineArgs(), "-runTests") >= 0 ? "grid-game-tests" : "grid-game");
        private Task _preferenceWrite = Task.CompletedTask;
        internal ProfileSession? Player => _saves.Current;
        private static bool LanguageProbe => Array.IndexOf(Environment.GetCommandLineArgs(), "-languageProbe") >= 0;

        private static SaveModule<string> Text(string id) => new SaveModule<string>(id, 1, SaveScope.Preference,
            Encoding.UTF8.GetBytes, Encoding.UTF8.GetString, s => !string.IsNullOrEmpty(s));

        public async Task<SaveStatus> SwitchPlayerAsync(string id)
        {
            if (Player?.Image.ProfileId == id) { return SaveStatus.Success; }
            if (Player != null && (_current != null || _windowOwner is GridRemotePanel)) { return SaveStatus.Busy; }
            await _preferenceWrite;
            string language = Language.Languages[0];
            InputProfiles next = Controls.Profiles;
            next.Load(new InputPreferences());
            bool imported = false;
            bool Validate(ProfileSession profile)
            {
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
            Language.RememberLanguage = value => QueuePreferences(value, Controls.Profiles.Save());
            Controls.RememberBindings = prefs => QueuePreferences(Language.Current, prefs);
            if (!imported)
            {
                QueuePreferences(language, next.Save());
                await _preferenceWrite;
            }
            return Player?.LastStatus ?? SaveStatus.Success;
        }

        private void QueuePreferences(string language, InputPreferences input)
        {
            if (Player == null) { Debug.LogWarning("Grid preferences unavailable"); return; }
            _preferenceWrite = WritePreferences(_preferenceWrite, Player, language, JsonUtility.ToJson(input));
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
