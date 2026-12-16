#nullable enable
using System;
using System.IO;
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
        event Action? SaveRequested;
        Task<SaveStatus> OpenAsync(string id, SaveRegistry registry, bool createIfMissing = true, Func<ProfileSession, bool>? validate = null);
    }

    public sealed class SaveService : IModule, IAsyncShutdownModule, ISaveService
    {
        private readonly string _game;
        private readonly float _interval;
        private FileSaveStore? _store;
        private SaveLifecycle? _events;
        private bool _opening;
        private int _generation;
        public ProfileSession? Current { get; private set; }
        public event Action? SaveRequested;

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
            _events.Bind(_interval, () => SaveRequested?.Invoke());
            return UniTask.FromResult<UniCoreException?>(null);
        }

        public void AfterStart(ICore core) { }

        // Only the owner switches profiles. A failed open leaves the current session installed.
        public async Task<SaveStatus> OpenAsync(string id, SaveRegistry registry, bool createIfMissing = true, Func<ProfileSession, bool>? validate = null)
        {
            if (_store == null) { return SaveStatus.Closed; }
            if (_opening) { return SaveStatus.Busy; }
            _opening = true;
            int generation = _generation;
            FileSaveStore store = _store;
            try
            {
                if (Current?.Image.ProfileId == id) { return SaveStatus.Success; }
                ProfileOpen result = await ProfileSession.OpenProfileAsync(store, registry, id);
                if (generation != _generation) { return SaveStatus.Closed; }
                if (result.Status == SaveStatus.NotFound && createIfMissing)
                {
                    result = await ProfileSession.CreateProfileAsync(store, registry, id);
                }
                if (generation != _generation) { return SaveStatus.Closed; }
                if (result.Session == null) { return result.Status; }
                if (validate != null && !validate(result.Session)) { return SaveStatus.Incompatible; }
                if (Current != null)
                {
                    SaveStatus status = await Current.CloseAsync();
                    if (status != SaveStatus.Success) { return status; }
                }
                if (generation != _generation) { return SaveStatus.Closed; }
                Current = result.Session;
                return SaveStatus.Success;
            }
            finally
            {
                if (generation == _generation) { _opening = false; }
            }
        }

        public async UniTask ShutdownAsync(ICore core, CancellationToken forcedExit)
        {
            _generation++;
            if (_events != null) { _events.enabled = false; }
            if (Current == null || forcedExit.IsCancellationRequested) { return; }
            SaveStatus status = await Current.CloseAsync().AsUniTask().AttachExternalCancellation(forcedExit);
            if (status != SaveStatus.Success && status != SaveStatus.Closed)
            {
                Debug.LogWarning("Unfinished save on shutdown: " + status);
            }
        }

        public void Shut(ICore core)
        {
            _generation++;
            _opening = false;
            if (_events != null)
            {
                _events.enabled = false;
                UnityEngine.Object.Destroy(_events.gameObject);
            }
            _events = null;
            _store = null;
            Current = null;
            SaveRequested = null;
        }
    }
}
