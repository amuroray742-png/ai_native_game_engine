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
        private readonly SaveService _saves = new SaveService(StoreName());
        private Task<SaveStatus> _preferenceWrite = Task.FromResult(SaveStatus.Success);
        private (string Language, string Bindings)? _pendingPreferences;
        private string? _retryProfile;
        private SavePoint? _resume;
        internal ProfileSession? Player => _saves.Current;
        internal bool SaveProfilesEnabled => !LanguageProbe;
        internal bool Switching { get; private set; }
        internal SaveStatus ProfileStatus { get; private set; } = SaveStatus.Success;
        internal event Action? ProfileChanged;

        private static string StoreName()
        {
#if UNITY_EDITOR || AINATIVE_ACCEPTANCE
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-runTests") >= 0) { return "grid-game-tests"; }
#endif
            return "grid-game";
        }

        private static bool LanguageProbe
        {
            get
            {
#if AINATIVE_ACCEPTANCE
                return Array.IndexOf(Environment.GetCommandLineArgs(), "-languageProbe") >= 0;
#else
                return false;
#endif
            }
        }

        private static SaveModule<string> Text(string id) => new SaveModule<string>(id, 1, SaveScope.Preference,
            Encoding.UTF8.GetBytes, Encoding.UTF8.GetString, s => !string.IsNullOrEmpty(s));

        public Task<SaveStatus> SwitchPlayerAsync(string id) => SwitchAsync(id, startup: false);

        internal Task<SaveStatus> ChangeOrRetryAsync()
        {
            string current = Player?.Image.ProfileId ?? "default";
            return SwitchPlayerAsync(_retryProfile ?? (ProfileStatus != SaveStatus.Success ? current :
                current == "default" ? "guest" : "default"));
        }

        private bool AtMenu => _current == null && _windowOwner is GridMenuScene &&
            (_navigation == null || _navigation.isDone);

        private async Task<SaveStatus> SwitchAsync(string id, bool startup)
        {
            if (Switching || (!startup && !AtMenu)) { return SaveStatus.Busy; }
            Switching = true;
            ProfileChanged?.Invoke();
            try
            {
                _retryProfile = id;
                ProfileStatus = await FlushPreferencesAsync();
                if (ProfileStatus != SaveStatus.Success) { return ProfileStatus; }
                if (Player?.Image.ProfileId != id)
                {
                    ProfileStatus = await OpenPlayerAsync(id, startup);
                }
                if (ProfileStatus == SaveStatus.Success) { _retryProfile = null; }
                return ProfileStatus;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or FormatException)
            {
                Debug.LogWarning("Grid profile unchanged: " + error.Message);
                return ProfileStatus = SaveStatus.Incompatible;
            }
            finally
            {
                Switching = false;
                ProfileChanged?.Invoke();
            }
        }

        private async Task<SaveStatus> OpenPlayerAsync(string id, bool startup)
        {
            string language = Language.Languages[0];
            InputProfiles next = Controls.Profiles;
            next.Load(new InputPreferences());
            async Task<SaveStatus> PrepareAsync(ProfileSession profile)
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
                if (!Language.Languages.Contains(language)) { return SaveStatus.Incompatible; }
                if (hasBindings)
                {
                    var prefs = JsonUtility.FromJson<InputPreferences>(profile.Read(Settings, Bindings));
                    if (prefs == null) { return SaveStatus.Invalid; }
                    next.Load(prefs);
                }
                Controls.ValidateEdit(next);
                if (!first && hasBindings && hasLanguage) { return SaveStatus.Success; }
                return await WritePreferencesAsync(profile, language, JsonUtility.ToJson(next.Save()));
            }

            void Install(ProfileSession profile)
            {
                if (this == null || (!startup && !AtMenu)) { throw new InvalidOperationException("Menu already closed."); }
                // ApplyEdit restores the old device paths on failure. No language change is visible until it succeeds.
                InputProfiles previous = Controls.Profiles;
                bool change = JsonUtility.ToJson(previous.Save()) != JsonUtility.ToJson(next.Save());
                if (change) { Controls.ApplyEdit(next); }
                try
                {
                    if (!Language.Select(language)) { throw new InvalidOperationException("Language unavailable."); }
                }
                catch
                {
                    if (change) { Controls.ApplyEdit(previous); }
                    throw;
                }
            }
            return await _saves.OpenAsync(id, Registry, prepare: PrepareAsync, install: Install);
        }

        private void QueuePreferences(string language, InputPreferences input)
        {
            if (Switching || Player == null) { return; }
            _pendingPreferences = (language, JsonUtility.ToJson(input));
            _preferenceWrite = SaveLatestAsync(_preferenceWrite, Player);
        }

        private async Task<SaveStatus> SaveLatestAsync(Task previous, ProfileSession session)
        {
            await previous;
            if (session != Player) { return SaveStatus.Closed; }
            if (_pendingPreferences is not { } pending) { return SaveStatus.Success; }
            SaveStatus status;
            try { status = await WritePreferencesAsync(session, pending.Language, pending.Bindings); }
            catch (Exception error)
            {
                Debug.LogWarning("Grid preferences pending: " + error.Message);
                status = SaveStatus.Unavailable;
            }
            if (session == Player && _pendingPreferences == pending)
            {
                if (status == SaveStatus.Success) { _pendingPreferences = null; }
                ProfileStatus = status;
                ProfileChanged?.Invoke();
            }
            return status;
        }

        private static async Task<SaveStatus> WritePreferencesAsync(ProfileSession session, string language, string input)
        {
            if (session.UnresolvedCommit is Guid id)
            {
                var previous = await session.ResolveCommitAsync(id);
                if (previous.Status == SaveStatus.OutcomeUnknown) { return previous.Status; }
            }
            SaveChange change = session.Begin(Settings).Set(Locale, language).Set(Bindings, input).Set(Imported, "1");
            SaveResult result = await session.CommitAsync(change);
            if (result.Status == SaveStatus.OutcomeUnknown) { result = await session.ResolveCommitAsync(result.CommitId); }
            return result.Status;
        }

        internal async Task<SaveStatus> FlushPreferencesAsync()
        {
            await _preferenceWrite;
            if (_pendingPreferences == null || Player == null) { return SaveStatus.Success; }
            _preferenceWrite = SaveLatestAsync(_preferenceWrite, Player);
            return await _preferenceWrite;
        }

        internal void ContinueGame()
        {
            if (!AtMenu || Switching || Player?.ContinuePoint == null) { return; }
            _resume = Player.ContinuePoint;
            Navigate("GridGameSingle");
        }

        private async Task<SaveStatus> BeforeExitAsync()
        {
            var status = await FlushPreferencesAsync();
            if (status != SaveStatus.Success) { return status; }
            GridGameBootstrap? game = _current?.Board;
            return game == null ? SaveStatus.Success : await game.SaveBeforeExitAsync();
        }

        private void RequestSave() => _current?.Board?.RequestSave();
    }
}
