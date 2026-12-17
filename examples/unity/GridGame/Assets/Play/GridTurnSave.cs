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
    public sealed partial class GridGameBootstrap
    {
        private long _savedTick;
        private bool _requested;
        private Task<SaveStatus> _operation = Task.FromResult(SaveStatus.Success);
        private LoadCandidate? _pendingPosition;
        private ProfileSession? _positionOwner;
        private SavePoint? _lastSave;
        private ProfileSession? _lastOwner;
        internal bool ExitBlocked { get; private set; }
        internal bool CanDiscard => ExitBlocked && TurnStatus != SaveStatus.OutcomeUnknown &&
            (_lastOwner ?? _positionOwner ?? UiApplication.Player)?.UnresolvedCommit == null;
        internal bool Unsaved => Session != null && Session.Tick != _savedTick;
        internal bool SaveBusy { get; private set; }
        internal bool SaveFailed => _lastSave != null;
        internal bool PositionPending => _pendingPosition != null;
        internal SaveStatus TurnStatus { get; private set; } = SaveStatus.Success;
        internal string SaveNote { get; private set; } = "";
        private bool Settled => UIReady && Session != null && !Host.IsFaulted &&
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
            _positionOwner = null;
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

        public Task<SaveStatus> LoadTurnAsync(string slot = "story", string point = "manual") =>
            LoadTurnAsync(UiApplication.Player, slot, point);

        internal Task<SaveStatus> LoadTurnAsync(ProfileSession? session, string slot, string point) =>
            RunAsync(() => LoadAsync(session, new SavePoint(slot, point)));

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
                _positionOwner = null;
                _lastSave = null;
                _lastOwner = null;
                SaveNote = "saved";
            }
            return result.Status;
        }

        private async Task<SaveStatus> LoadAsync(ProfileSession? session, SavePoint point)
        {
            if (session == null) { return SaveStatus.Unavailable; }
            if (!Settled || PositionPending || SaveFailed) { return SaveStatus.Busy; }
            ProfileSession? active = UiApplication.Player;
            GridHost previous = Session;
            long tick = previous.Tick;
            bool protect = tick != _savedTick;
            LoadCandidate? candidate;
            SnapshotData snapshot;
            do
            {
                PreparedLoad result = await new MigrationPlan().PrepareLoadAsync(session, point);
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
#if UNITY_EDITOR
            BindTrialControls(snapshot.Configuration);
#endif
            // The match has already changed. Keep its result separate from the continue marker.
            _pendingPosition = candidate;
            _positionOwner = session;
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

        private async Task<SaveStatus> WritePositionAsync()
        {
            LoadCandidate? pending = _pendingPosition;
            ProfileSession? session = _positionOwner;
            if (pending == null || session == null) { return SaveStatus.NotFound; }
            SaveResult result;
            if (session.UnresolvedCommit is Guid id)
            {
                result = await session.ResolveCommitAsync(id);
                if (result.Status == SaveStatus.NotFound) { return await WritePositionAsync(); }
            }
            else
            {
                if (!pending.IsCurrent) { return TurnStatus = SaveStatus.Conflict; }
                result = await session.CommitAsync(pending.Accept().ContinueHere());
                if (result.Status == SaveStatus.OutcomeUnknown) { result = await session.ResolveCommitAsync(result.CommitId); }
            }
            if (this == null || pending != _pendingPosition) { return SaveStatus.Closed; }
            if (result.Succeeded)
            {
                _pendingPosition = null;
                _positionOwner = null;
                SaveNote = "loaded";
            }
            return TurnStatus = result.Status;
        }

        internal Task<SaveStatus> SaveOrRetryAsync()
        {
            if (PositionPending) { return RetryPositionAsync(); }
            return _lastSave == null ? SaveTurnAsync() : SaveTurnAsync(_lastOwner, _lastSave.Slot, _lastSave.Id);
        }

        private async Task<SaveStatus> SaveLatestAsync()
        {
            if (Session == null) { return SaveStatus.Success; }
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

        private void RestartSafely()
        {
            if (SaveBusy) { return; }
            if (Session == null || (Frames.Presented.State.Winner.HasValue && !SaveFailed && !PositionPending))
            { Restart(); return; }
            LeaveAsync(restart: true).Forget(Debug.LogException);
        }

        internal void DiscardAndLeave()
        {
            if (SaveBusy || !CanDiscard) { return; }
            if (_lastSave != null && _lastOwner?.DiscardFailed(_lastSave) != true) { return; }
            if (_pendingPosition != null && _positionOwner?.DiscardFailed(_pendingPosition.Point) != true) { return; }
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
                ExitBlocked = status != SaveStatus.Busy;
                return;
            }
            if (restart) { Restart(); }
            else { UiApplication.Navigate("GridGame"); }
        }
    }
}
