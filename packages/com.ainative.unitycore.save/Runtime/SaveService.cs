#nullable enable
using System;
using System.IO;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AiNative.Save;
using AiNative.Save.Storage;
using AiNative.UnityCore.Exceptions;
using AiNative.UnityCore.Interfaces;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace AiNative.UnityCore.Save
{
    public interface ISaveService
    {
        ProfileSession? Current { get; }
        string? UnresolvedProfile { get; }
        event Action? SaveRequested;
        event Func<Task<SaveStatus>>? SaveBeforeExit;
        event Action<SaveStatus>? ExitBlocked;
        Task<SaveStatus> FlushBeforeExitAsync();
        void DiscardAndQuit();
        Task<IReadOnlyList<ProfileSummary>> ListProfilesAsync();
        Task<IReadOnlyList<RecoveryOption>> InspectRecoveryAsync(string id);
        Task<SaveResult> RescueConfirmedAsync(RecoveryOption option, string destination, SaveRegistry registry, MigrationPlan plan);
        Task<SaveResult> RestoreConfirmedAsync(RecoveryOption option, SaveRegistry registry, MigrationPlan plan);
        Task<SaveStatus> OpenAsync(string id, SaveRegistry registry, bool createIfMissing = true, Func<ProfileSession, bool>? validate = null,
            Func<ProfileSession, Task<SaveStatus>>? prepare = null, Action<ProfileSession>? install = null);
    }

    public sealed class SaveService : IModule, IAsyncShutdownModule, ISaveService
    {
        private readonly string _game;
        private readonly float _interval;
        private FileSaveStore? _store;
        private SaveLifecycle? _events;
        private bool _opening;
        public string? UnresolvedProfile { get; private set; }
        private Guid? _recoveryCommit;
        private int _generation;
        public ProfileSession? Current { get; private set; }
        public event Action? SaveRequested;
        public event Func<Task<SaveStatus>>? SaveBeforeExit;
        public event Action<SaveStatus>? ExitBlocked;
        private bool _quitting;
        private bool _quitApproved;

        public SaveService(string game, float intervalSeconds = 45)
        {
            _game = SaveId.Check(game);
            _interval = intervalSeconds;
        }

#if UNITY_EDITOR
        public bool UseTestStore { get; set; }
#endif
        public string GetModuleName() => "AiNative.UnityCore.Save";
        public void OnRegister(ICore core) => core.RegisterInterface<ISaveService, SaveService>(this);

        public UniTask<UniCoreException?> Initialize(ICore core, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string folder = "saves";
#if UNITY_EDITOR
            folder = UseTestStore ? "saves-test" : "saves-dev";
#endif
            _store = new FileSaveStore(Path.Combine(Application.persistentDataPath, folder, _game));
            return UniTask.FromResult<UniCoreException?>(null);
        }

        public void AfterInitialize(ICore core) { }

        public UniTask<UniCoreException?> Start(ICore core, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var root = new GameObject("Player saves");
            UnityEngine.Object.DontDestroyOnLoad(root);
            _events = root.AddComponent<SaveLifecycle>();
            _events.Bind(_interval, () =>
            {
                if (_opening || _quitting || _quitApproved) { return false; }
                SaveRequested?.Invoke();
                return true;
            });
            _quitting = _quitApproved = false;
#if !UNITY_EDITOR
            Application.wantsToQuit += WantsToQuit;
#endif
            return UniTask.FromResult<UniCoreException?>(null);
        }

        public void AfterStart(ICore core) { }

        // Only the owner switches profiles. A failed open leaves the current session installed.
        public async Task<SaveStatus> OpenAsync(string id, SaveRegistry registry, bool createIfMissing = true, Func<ProfileSession, bool>? validate = null,
            Func<ProfileSession, Task<SaveStatus>>? prepare = null, Action<ProfileSession>? install = null)
        {
            if (_store == null) { return SaveStatus.Closed; }
            if (_opening || _quitting || _quitApproved) { return SaveStatus.Busy; }
            if (UnresolvedProfile != null && UnresolvedProfile != id) { return SaveStatus.OutcomeUnknown; }
            _opening = true;
            int generation = _generation;
            FileSaveStore store = _store;
            SaveStatus FailedOpen(SaveStatus status)
            {
                if (generation == _generation && status == SaveStatus.OutcomeUnknown) { UnresolvedProfile = id; }
                return status;
            }
            try
            {
                ProfileSession? next = Current;
                if (next == null || next.Image.ProfileId != id)
                {
                    Guid? expected = _recoveryCommit;
                    SaveStatus previous = await Task.Run(() => Reconcile(store, id, expected));
                    if (generation != _generation) { return SaveStatus.Closed; }
                    if (previous != SaveStatus.Success) { return FailedOpen(previous); }
                    UnresolvedProfile = null; _recoveryCommit = null;
                    ProfileOpen result = await ProfileSession.OpenProfileAsync(store, registry, id);
                    if (generation != _generation) { return SaveStatus.Closed; }
                    if (result.Status == SaveStatus.NotFound && createIfMissing)
                    {
                        result = await ProfileSession.CreateProfileAsync(store, registry, id);
                    }
                    if (generation != _generation) { return SaveStatus.Closed; }
                    if (result.Session == null) { return FailedOpen(result.Status); }
                    next = result.Session;
                }
                if (!next.Uses(registry) || (validate != null && !validate(next))) { return SaveStatus.Incompatible; }
                if (prepare != null)
                {
                    SaveStatus prepared = await prepare(next);
                    if (prepared != SaveStatus.Success) { return FailedOpen(prepared); }
                }
                if (generation != _generation) { return SaveStatus.Closed; }
                void Install()
                {
                    if (generation != _generation) { throw new OperationCanceledException(); }
                    install?.Invoke(next);
                    Current = next;
                    UnresolvedProfile = null; _recoveryCommit = null;
                }
                if (Current != null && Current != next)
                {
                    return await Current.CloseAsync(beforeClose: Install, validateReplacement: () => next.IsCurrentAsync());
                }
                if (!await next.IsCurrentAsync()) { return SaveStatus.Conflict; }
                Install();
                return SaveStatus.Success;
            }
            finally
            {
                if (generation == _generation) { _opening = false; }
            }
        }

        private static SaveStatus Reconcile(FileSaveStore store, string id, Guid? expected)
        {
            try
            {
                // A missing directory cannot establish whether a recovery was published.
                if (!((expected ?? store.PendingCommit(id)) is Guid receipt)) { return SaveStatus.Success; }
                SaveResult result = store.ResolveCommit(id, receipt);
                return result.Status == SaveStatus.NotFound ? SaveStatus.Success : result.Status;
            }
            catch (InvalidDataException) { return SaveStatus.Corrupt; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return SaveStatus.Unavailable;
            }
        }

        public Task<IReadOnlyList<ProfileSummary>> ListProfilesAsync() =>
            (_store ?? throw new InvalidOperationException("Service unavailable.")).ListProfilesAsync();

        public Task<IReadOnlyList<RecoveryOption>> InspectRecoveryAsync(string id)
        {
            var store = _store ?? throw new InvalidOperationException("Service unavailable.");
            return Task.Run(() => store.InspectRecovery(id));
        }

        public Task<SaveResult> RestoreConfirmedAsync(RecoveryOption option, SaveRegistry registry, MigrationPlan plan) =>
            Recover(option, registry, plan, null);

        public Task<SaveResult> RescueConfirmedAsync(RecoveryOption option, string destination, SaveRegistry registry, MigrationPlan plan) =>
            Recover(option, registry, plan, SaveId.Check(destination));

        private async Task<SaveResult> Recover(RecoveryOption option, SaveRegistry registry, MigrationPlan plan, string? destination)
        {
            var store = _store ?? throw new InvalidOperationException("Service unavailable.");
            if (_opening || _quitting || _quitApproved || UnresolvedProfile != null ||
                Current?.Image.ProfileId == option.Image.ProfileId || (destination != null && Current?.Image.ProfileId == destination))
            {
                return new SaveResult(SaveStatus.Busy);
            }
            _opening = true;
            int generation = _generation;
            try
            {
                var result = destination == null ? await store.RestoreConfirmedAsync(option, registry, plan) :
                    await store.RescueConfirmedAsync(option, destination, registry, plan);
                if (generation == _generation && result.Status == SaveStatus.OutcomeUnknown)
                {
                    UnresolvedProfile = destination ?? option.Image.ProfileId;
                    _recoveryCommit = result.CommitId;
                }
                return result;
            }
            finally { if (generation == _generation) { _opening = false; } }
        }

        public async Task<SaveStatus> FlushBeforeExitAsync()
        {
            if (_opening) { return SaveStatus.Busy; }
            if (UnresolvedProfile != null) { return SaveStatus.OutcomeUnknown; }
            int generation = _generation;
            ProfileSession? session = Current;
            var owners = SaveBeforeExit;
            bool StillCurrent() => generation == _generation && !_opening && session == Current && owners == SaveBeforeExit;
            if (owners != null)
            {
                foreach (Func<Task<SaveStatus>> capture in owners.GetInvocationList())
                {
                    SaveStatus status = await capture();
                    if (status != SaveStatus.Success) { return status; }
                    if (!StillCurrent()) { return SaveStatus.Conflict; }
                }
            }
            if (session == null) { return SaveStatus.Success; }
            SaveStatus flushed = await session.FlushAsync();
            return StillCurrent() ? flushed : SaveStatus.Conflict;
        }

        private bool WantsToQuit()
        {
            if (_quitApproved || (Current == null && !_opening && UnresolvedProfile == null && SaveBeforeExit == null)) { return true; }
            if (!_quitting) { RequestQuitAsync().Forget(Debug.LogException); }
            return false;
        }

        private async UniTask RequestQuitAsync()
        {
            _quitting = true;
            int generation = _generation;
            // Do not re-enter Unity's original wantsToQuit callback synchronously.
            await UniTask.Yield();
            if (generation != _generation) { return; }
            SaveStatus status;
            try { status = await FlushBeforeExitAsync(); }
            catch (Exception error)
            {
                Debug.LogException(error);
                status = SaveStatus.Unavailable;
            }
            if (generation != _generation) { return; }
            _quitting = false;
            if (status == SaveStatus.Success)
            {
                _quitApproved = true;
                Application.Quit();
                return;
            }
            Debug.LogWarning("Save before quit: " + status);
            ExitBlocked?.Invoke(status);
        }

        public void DiscardAndQuit()
        {
            if (_opening || _quitting || UnresolvedProfile != null || Current?.UnresolvedCommit != null) { return; }
            _quitApproved = true;
            Application.Quit();
        }

        public async UniTask ShutdownAsync(ICore core, CancellationToken forcedExit)
        {
            _generation++;
            if (_events != null) { _events.enabled = false; }
            if (forcedExit.IsCancellationRequested || _quitApproved) { return; }
            SaveStatus status = await FlushBeforeExitAsync().AsUniTask().AttachExternalCancellation(forcedExit);
            if (status == SaveStatus.Success && Current != null)
            {
                status = await Current.CloseAsync().AsUniTask().AttachExternalCancellation(forcedExit);
            }
            if (status != SaveStatus.Success && status != SaveStatus.Closed)
            {
                throw new InvalidOperationException("Unfinished save on shutdown: " + status);
            }
        }

        public void Shut(ICore core)
        {
            _generation++;
            _opening = false;
            Application.wantsToQuit -= WantsToQuit;
            SaveBeforeExit = null;
            ExitBlocked = null;
            if (_events != null)
            {
                _events.enabled = false;
                UnityEngine.Object.Destroy(_events.gameObject);
            }
            _events = null;
            UnresolvedProfile = null; _recoveryCommit = null;
            _store = null;
            Current = null;
            SaveRequested = null;
        }
    }
}
