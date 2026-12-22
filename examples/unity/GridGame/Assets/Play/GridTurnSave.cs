#nullable enable
using System;
using System.Text;
using System.Threading.Tasks;
using AiNative.GridGame.Hosting;
using AiNative.Hosting;
using AiNative.Save;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace AiNative.Examples.GridGame.Play
{
    /// <summary>安装只执行一次。使用同一份结果核对或重试续玩位置，不再安装对局。</summary>
    public sealed class GridTurnLoad
    {
        private readonly ProfileSession? _owner;
        private readonly LoadCandidate? _candidate;
        private readonly GridGameBootstrap? _host;
        private readonly GridHost? _installed;
        private readonly ProfileSession? _active;

        internal SavePoint Point => _candidate!.Point;
        internal ProfileSession? Owner => _owner;
        public SaveStatus LoadStatus { get; }
        public bool Installed => LoadStatus == SaveStatus.Success;
        public SaveStatus? ContinueStatus { get; private set; }
        public Guid? UnconfirmedCommit { get; private set; }
        public Exception? ContinueError { get; private set; }

        internal GridTurnLoad(SaveStatus failure) => LoadStatus = failure;

        internal GridTurnLoad(GridGameBootstrap host, ProfileSession owner, LoadCandidate candidate)
        {
            LoadStatus = SaveStatus.Success;
            _host = host;
            _installed = host.Session;
            _active = host.UiApplication.Player;
            _owner = owner;
            _candidate = candidate;
        }

        public Task<SaveStatus> RetryContinueAsync()
        {
            if (!Installed) { return Task.FromResult(LoadStatus); }
            if (ContinueStatus == SaveStatus.Success) { return Task.FromResult(SaveStatus.Success); }
            // 场景退出后仍须核对原档案已发布的提交。WritePositionAsync 在重写前会再次检查宿主。
            if (_host == null) { return WritePositionAsync(); }
            return _host.RetryPositionAsync(this);
        }

        internal async Task<SaveStatus> WritePositionAsync()
        {
            if (_owner == null || _candidate == null) { return LoadStatus; }
            try
            {
                if (UnconfirmedCommit is Guid id)
                {
                    SaveResult resolved = await _owner.ResolveCommitAsync(id);
                    if (resolved.Status == SaveStatus.OutcomeUnknown) { return resolved.Status; }
                    UnconfirmedCommit = null;
                    if (resolved.Status != SaveStatus.NotFound)
                    {
                        ContinueStatus = resolved.Status;
                        return resolved.Status;
                    }
                }
                if (_host == null || !_host.isActiveAndEnabled || _host.Session != _installed ||
                    _host.UiApplication.Player != _active || !_candidate.IsCurrent)
                {
                    ContinueStatus = SaveStatus.Conflict;
                    return SaveStatus.Conflict;
                }
                SaveResult receipt = await _owner.CommitAsync(_candidate.Accept().ContinueHere());
                ContinueStatus = receipt.Status;
                if (receipt.Status == SaveStatus.OutcomeUnknown) { UnconfirmedCommit = receipt.CommitId; }
                return receipt.Status;
            }
            // 存储可能在发布后抛错。队列已冻结该提交，先让调用方拿到安装结果及核对入口。
            catch (Exception error) when (_owner.UnresolvedCommit.HasValue)
            {
                ContinueError = error;
                ContinueStatus = SaveStatus.OutcomeUnknown;
                UnconfirmedCommit = _owner.UnresolvedCommit;
                return SaveStatus.OutcomeUnknown;
            }
        }
    }

    public sealed partial class GridGameBootstrap
    {
        private long _savedTick;
        private bool _requested;
        private Task<SaveStatus> _operation = Task.FromResult(SaveStatus.Success);
        private GridTurnLoad? _pendingPosition;
        private SavePoint? _lastSave;
        private ProfileSession? _lastOwner;
        internal bool ExitBlocked { get; private set; }
        internal bool CanDiscard => ExitBlocked && TurnStatus != SaveStatus.OutcomeUnknown &&
            (_lastOwner ?? _pendingPosition?.Owner ?? UiApplication.Player)?.UnresolvedCommit == null;
        internal bool Unsaved => Session != null && Session.Tick != _savedTick;
        internal bool SaveBusy { get; private set; }
        internal bool SaveFailed => _lastSave != null;
        internal bool PositionPending => _pendingPosition != null;
        internal SaveStatus TurnStatus { get; private set; } = SaveStatus.Success;
        internal string SaveNote { get; private set; } = "";
        private bool Settled =>
#if UNITY_EDITOR
            TrialControls?.CanSaveProgress == true &&
#endif
            isActiveAndEnabled && UIReady && Session != null && !Host.IsFaulted &&
            Session.Pending == 0 && Frames.PendingCount == 0 && _active == null;

        private HostEnvironment SaveEnvironment()
        {
#if UNITY_EDITOR
            return TrialEnvironment();
#else
            return new HostEnvironment(Application.unityVersion, Application.platform.ToString(), SystemInfo.processorType,
                JsonData.Write(w =>
                {
                    w.WriteStartObject();
                    w.WriteString("player", JsonData.Hash(Encoding.UTF8.GetBytes(Application.buildGUID)));
                    w.WriteEndObject();
                }));
#endif
        }

        private void ResetSaveState()
        {
            _savedTick = Session.Tick;
            ExitBlocked = false;
            _pendingPosition = null;
            _requested = false;
            _lastSave = null;
            _lastOwner = null;
            SaveNote = "";
            TurnStatus = SaveStatus.Success;
        }

        internal void ReportBlockedExit(SaveStatus status)
        {
            TurnStatus = status;
            ExitBlocked = status != SaveStatus.Busy;
            if (_hud != null && _hud.Connected) { _hud.RefreshSaveState(); }
        }

        internal void RequestSave() => _requested = true;

        private void PumpSaveRequests()
        {
            if (!_requested || SaveBusy || !Settled) { return; }
            _requested = false;
            if ((_savedTick != Session.Tick || SaveFailed) && !PositionPending)
            {
                RunAsync(SaveLatestAsync).AsUniTask().Forget(Debug.LogException);
            }
        }

        public Task<SaveStatus> SaveTurnAsync(string slot = "story", string point = "manual") =>
            SaveTurnAsync(UiApplication.Player, slot, point);

        internal Task<SaveStatus> SaveTurnAsync(ProfileSession? session, string slot, string point) =>
            RunAsync(() => CaptureAsync(session, new SavePoint(slot, point), automatic: false));

        public Task<GridTurnLoad> LoadTurnAsync(string slot = "story", string point = "manual") =>
            LoadTurnAsync(UiApplication.Player, slot, point);

        internal async Task<GridTurnLoad> LoadTurnAsync(ProfileSession? session, string slot, string point)
        {
            GridTurnLoad? installed = null;
            SaveStatus status = await RunAsync(() => LoadAsync(session, new SavePoint(slot, point), load => installed = load));
            return installed ?? new GridTurnLoad(status);
        }

        private Task<SaveStatus> RunAsync(Func<Task<SaveStatus>> action)
        {
            if (SaveBusy) { return Task.FromResult(SaveStatus.Busy); }
            _operation = PerformAsync(action);
            return _operation;
        }

        private async Task<SaveStatus> PerformAsync(Func<Task<SaveStatus>> action)
        {
            SaveBusy = true;
            GridHudModel owner = _hud;
            SaveStatus status;
            try
            {
                // An automatic request can start after Draw. Cancel interaction before
                // the next EventSystem pass, not on the next presentation frame.
                owner.RefreshSaveState();
                status = await action();
            }
            catch (ProtocolException) { status = SaveStatus.Incompatible; }
            catch (Exception error)
            {
                Debug.LogWarning("Grid save interrupted: " + error.Message);
                status = SaveStatus.Unavailable;
            }
            finally { SaveBusy = false; }
            if (this != null && owner == _hud && owner.Connected)
            {
                if (!PositionPending) { TurnStatus = status; }
                if (status != SaveStatus.Success) { SaveNote = ""; }
                owner.RefreshSaveState();
            }
            return status;
        }

        private async Task<SaveStatus> CaptureAsync(ProfileSession? session, SavePoint target, bool automatic,
            bool continueHere = true)
        {
            if (session == null) { return SaveStatus.Unavailable; }
            if (!Settled || PositionPending) { return SaveStatus.Busy; }
            if (_lastSave != null && (_lastOwner != session || _lastSave.Prefix != target.Prefix))
            { return SaveStatus.Busy; }
            GridHost board = Session;
            if (session == UiApplication.Player)
            {
                var preferences = await UiApplication.FlushPreferencesAsync();
                if (preferences != SaveStatus.Success) { return preferences; }
            }
            if (session.UnresolvedCommit is Guid id)
            {
                var resolved = await session.ResolveCommitAsync(id);
                if (resolved.Status == SaveStatus.OutcomeUnknown) { return resolved.Status; }
            }
            if (!Settled || Session != board) { return SaveStatus.Conflict; }
            long tick = board.Tick;
            var snapshot = StateCodec.Encode(Module, Configuration, board, SaveEnvironment());
            SaveChange change = session.Begin(target).Set(GridUiApplication.Turn, JsonData.CanonicalBytes(snapshot))
                .Describe("Tick " + tick);
            if (continueHere) { change.ContinueHere(); }
            _lastSave = target;
            _lastOwner = session;
            SaveResult result = automatic ? await session.RequestAutoSave(change).Completion : await session.CommitAsync(change);
            if (result.Status == SaveStatus.OutcomeUnknown) { result = await session.ResolveCommitAsync(result.CommitId); }
            if (this == null || board != Session) { return SaveStatus.Closed; }
            if (result.Succeeded)
            {
                _savedTick = tick;
                ExitBlocked = false;
                _pendingPosition = null;
                _lastSave = null;
                _lastOwner = null;
                SaveNote = "saved";
            }
            return result.Status;
        }

        private async Task<SaveStatus> LoadAsync(ProfileSession? session, SavePoint point, Action<GridTurnLoad> installed)
        {
            if (session == null) { return SaveStatus.Unavailable; }
            if (!Settled || PositionPending || SaveFailed || session.UnresolvedCommit.HasValue) { return SaveStatus.Busy; }
            ProfileSession? active = UiApplication.Player;
            GridHost previous = Session;
            long tick = previous.Tick;
            bool protect = tick != _savedTick;
            LoadCandidate? candidate;
            SnapshotData snapshot;
            do
            {
                PreparedLoad result = await new MigrationPlan(validate: data => data.Has(GridUiApplication.Turn)).PrepareLoadAsync(session, point);
                candidate = result.Candidate;
                if (candidate == null) { return result.Status; }
                if (!await candidate.IsCurrentAsync() || this == null || !Settled || Session != previous ||
                    tick != previous.Tick || !candidate.IsCurrent || UiApplication.Player != active)
                { return SaveStatus.Conflict; }

                snapshot = StateCodec.Read(JsonData.Parse(candidate.Get(GridUiApplication.Turn)), new GameRegistry(Module));
                if (JsonData.Hash(Configuration) != JsonData.Hash(snapshot.Configuration)) { return SaveStatus.Incompatible; }
                if (!protect) { break; }

                // Validate the actual restore before touching any point. The safety copy changes
                // the commit, so prepare the requested point again against that new baseline.
                StateCodec.Restore(snapshot, SaveEnvironment()).Dispose();
                var target = SafetyPoint(point, session.ContinuePoint);
                var saved = await CaptureAsync(session, target, automatic: false, continueHere: false);
                if (saved != SaveStatus.Success) { return saved; }
                protect = false;
            } while (true);
            Install(snapshot.Configuration, () => (GridHost)StateCodec.Restore(snapshot, SaveEnvironment()));
            ResetSaveState();
#if UNITY_EDITOR
            BindTrialControls(snapshot.Configuration);
#endif
            // The match has already changed. Keep its result separate from the continue marker.
            _pendingPosition = new GridTurnLoad(this, session, candidate);
            installed(_pendingPosition);
            SaveNote = "loaded";
            try { await WritePositionAsync(); }
            catch (Exception error)
            {
                Debug.LogWarning("Continue marker pending: " + error.Message);
                TurnStatus = SaveStatus.Unavailable;
            }
            return SaveStatus.Success;
        }

        private static SavePoint SafetyPoint(SavePoint requested, SavePoint? previous)
        {
            foreach (string id in new[] { "auto", "auto-previous" })
            {
                var point = new SavePoint("story", id);
                if (point.Prefix != requested.Prefix && point.Prefix != previous?.Prefix) { return point; }
            }
            return new SavePoint("story", "auto-safe");
        }

        public Task<SaveStatus> RetryPositionAsync() => RunAsync(WritePositionAsync);

        internal Task<SaveStatus> RetryPositionAsync(GridTurnLoad load) =>
            load == _pendingPosition ? RetryPositionAsync() : Task.FromResult(SaveStatus.Conflict);

        private async Task<SaveStatus> WritePositionAsync()
        {
            GridTurnLoad? pending = _pendingPosition;
            if (pending == null) { return SaveStatus.NotFound; }
            SaveStatus status = await pending.WritePositionAsync();
            if (this == null || pending != _pendingPosition) { return SaveStatus.Closed; }
            if (status == SaveStatus.Success)
            {
                _pendingPosition = null;
                SaveNote = "loaded";
            }
            return TurnStatus = status;
        }

        internal Task<SaveStatus> SaveOrRetryAsync()
        {
            if (PositionPending) { return RetryPositionAsync(); }
            return _lastSave == null ? SaveTurnAsync() : SaveTurnAsync(_lastOwner, _lastSave.Slot, _lastSave.Id);
        }

        private async Task<SaveStatus> SaveLatestAsync()
        {
            if (Session == null) { return SaveStatus.Success; }
#if UNITY_EDITOR
            // A trial is disposable. Never publish it as player progress on exit or restart.
            if (TrialControls?.CanSaveProgress == false && !SaveFailed && !PositionPending &&
                UiApplication.Player?.UnresolvedCommit == null) { return SaveStatus.Success; }
#endif
            if (!Settled) { return SaveStatus.Busy; }
            if (_lastSave != null) { return await CaptureAsync(_lastOwner, _lastSave, automatic: false); }
            if (PositionPending)
            {
                var status = await WritePositionAsync();
                if (status != SaveStatus.Success) { return status; }
            }
            if (Session.Tick == _savedTick) { return SaveStatus.Success; }
            string next = UiApplication.Player?.ContinuePoint?.Id == "auto" ? "auto-previous" : "auto";
            return await CaptureAsync(UiApplication.Player, new SavePoint("story", next), automatic: true);
        }

        internal async Task<SaveStatus> SaveBeforeExitAsync()
        {
            await _operation;
            return this == null ? SaveStatus.Closed : await RunAsync(SaveLatestAsync);
        }

        public void Restart()
        {
            if (SaveBusy) { return; }
            if (Session == null) { StartMatch(); return; }
            LeaveAsync(restart: true).Forget(Debug.LogException);
        }

        internal void DiscardAndLeave()
        {
            if (SaveBusy || !CanDiscard) { return; }
            if (_lastSave != null && _lastOwner?.DiscardFailed(_lastSave) != true) { return; }
            if (_pendingPosition != null && _pendingPosition.Owner?.DiscardFailed(_pendingPosition.Point) != true) { return; }
            ResetSaveState();
            UiApplication.Navigate("GridGame");
        }

        internal void ReturnToMenu()
        {
            if (!SaveBusy) { LeaveAsync(restart: false).Forget(Debug.LogException); }
        }

        private async UniTask LeaveAsync(bool restart)
        {
            GridHudModel owner = _hud;
            SaveStatus status = await RunAsync(SaveLatestAsync);
            if (this == null || !owner.Connected || owner != _hud) { return; }
            if (status != SaveStatus.Success)
            {
                ReportBlockedExit(status);
                return;
            }
            if (restart) { StartMatch(); }
            else { UiApplication.Navigate("GridGame"); }
        }
    }
}
