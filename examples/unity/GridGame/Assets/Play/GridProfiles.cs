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
        private static readonly SavePoint Settings = new SavePoint("settings", "preferences");
        internal static readonly SaveModule<byte[]> Turn = new SaveModule<byte[]>("turn", 1, SaveScope.Point,
            bytes => bytes, bytes => bytes, bytes => bytes.Length > 0);
        private static readonly SaveRegistry Registry = new SaveRegistry(Turn, Locale, Bindings, Imported);
        private readonly SaveService _saves = new SaveService(StoreName());
        private Task<SaveStatus> _preferenceWrite = Task.FromResult(SaveStatus.Success);
        private (long Sequence, string Language, string Bindings)? _pendingPreferences;
        private long _preferenceSequence;
        private string? _retryProfile;
        private SavePoint? _resume;
        internal ProfileSession? Player => _saves.Current;
        internal bool SaveProfilesEnabled => !LanguageProbe;
        internal bool Switching { get; private set; }
        internal SaveStatus ProfileStatus { get; private set; } = SaveStatus.Success;
        internal event Action? ProfileChanged;

        private static string StoreName()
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

#if AINATIVE_ACCEPTANCE
        private const string PreferenceId = "GridGame.Acceptance";
#else
        private const string PreferenceId = "GridGame";
#endif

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
                if (this == null || !isActiveAndEnabled) { return SaveStatus.Closed; }
                if (!startup && !AtMenu) { return SaveStatus.Busy; }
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
                    if (!Language.TryReadLegacy(out var legacyLanguage) || !Controls.TryReadLegacy(out var legacyBindings))
                    { return SaveStatus.Invalid; }
                    language = legacyLanguage ?? _originalLanguage;
                    if (legacyBindings != null) { next.Load(legacyBindings); }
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
                if (!first && hasBindings && hasLanguage) { return SaveStatus.Success; }
                return await WritePreferencesAsync(profile, language, JsonUtility.ToJson(next.Save()));
            }

            void Install(ProfileSession profile)
            {
                if (this == null || !isActiveAndEnabled || (!startup && !AtMenu)) { throw new InvalidOperationException("Menu already closed."); }
                // ApplyEdit restores the old device paths on failure. No language change is visible until it succeeds.
                InputProfiles previous = Controls.Profiles;
                bool change = JsonUtility.ToJson(previous.Save()) != JsonUtility.ToJson(next.Save());
                if (change) { Controls.InstallProfile(next); }
                try
                {
                    if (!Language.Select(language)) { throw new InvalidOperationException("Language unavailable."); }
                }
                catch
                {
                    if (change) { Controls.InstallProfile(previous); }
                    throw;
                }
            }
            SaveStatus status = await _saves.OpenAsync(id, Registry, prepare: PrepareAsync, install: Install);
            if (status == SaveStatus.Success && Player is ProfileSession owner)
            {
                // Retired menu callbacks must not write to the newly installed profile.
                Language.RememberLanguage = value => _ = QueuePreferences(owner, value, Controls.Profiles.Save());
                Controls.RememberBindings = prefs => QueuePreferences(owner, Language.Current, prefs);
            }
            return status;
        }

        private async Task<bool> QueuePreferences(ProfileSession? owner, string language, InputPreferences input)
        {
            if (owner != Player) { return false; }
            if (Switching || Player == null)
            {
                ProfileStatus = SaveStatus.Busy;
                ProfileChanged?.Invoke();
                return false;
            }
            var pending = (++_preferenceSequence, language, JsonUtility.ToJson(input));
            _pendingPreferences = pending;
            _preferenceWrite = SaveLatestAsync(_preferenceWrite, Player, pending);
            return await _preferenceWrite == SaveStatus.Success;
        }

        private async Task<SaveStatus> SaveLatestAsync(Task previous, ProfileSession session, (long Sequence, string Language, string Bindings) pending)
        {
            await previous;
            if (session != Player) { return SaveStatus.Closed; }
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
            if (_pendingPreferences is not { } pending) { return SaveStatus.Success; }
            if (Player == null) { return SaveStatus.Unavailable; }
            _preferenceWrite = SaveLatestAsync(_preferenceWrite, Player, pending);
            return await _preferenceWrite;
        }

        internal void ContinueGame()
        {
            if (!AtMenu || Switching || Player?.ContinuePoint == null) { return; }
            _resume = Player.ContinuePoint;
            Navigate("GridGameSingle");
        }

        private void OnSaveExitBlocked(SaveStatus status)
        {
            ProfileStatus = status;
            ProfileChanged?.Invoke();
            _current?.Board?.ReportBlockedExit(status);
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
