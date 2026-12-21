#nullable enable
using System;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;
using AiNative.Hosting;
using AiNative.Save;
using Cysharp.Threading.Tasks;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace AiNative.Examples.PhysicsPlay
{
    public sealed partial class SandboxFrontend
    {
        private static readonly SavePoint LastMatch = new SavePoint("practice", "match");
        private static readonly SaveModule<byte[]> ArenaSnapshot = new SaveModule<byte[]>("arena", 1, SaveScope.Point,
            bytes => bytes, bytes => bytes, bytes => bytes.Length > 0);
        private static readonly SaveModule<ulong> Kickoff = new SaveModule<ulong>("seed", 1, SaveScope.Point,
            n => Encoding.UTF8.GetBytes(n.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            bytes => ulong.Parse(Encoding.UTF8.GetString(bytes), System.Globalization.CultureInfo.InvariantCulture), _ => true);
        internal static readonly SaveRegistry SaveModules = new SaveRegistry(ArenaSnapshot, Kickoff);

        private enum Intent { None, Automatic, Manual, Leave }
        private Intent _request;
        private Task<SaveStatus> _writer = Task.FromResult(SaveStatus.Success);
        private bool _writing;
        private bool _leaving;
        private long _savedTick;
        private double _leaveDeadline;
        private SavePoint? _pendingPosition;
        private SavePoint? _retryPoint;
        internal bool Loading { get; private set; }
        internal bool SaveBusy => Loading || _writing || _request != Intent.None;
        internal bool WaitingForManual => _request == Intent.Manual;
        internal bool HasFailedPoint => _retryPoint != null;
        internal bool ExitPending => _leaving || _request == Intent.Leave;
        internal bool CanDiscard { get; private set; }
        internal bool HasManual => _app.Saves.Current?.Image.Blocks.ContainsKey(ArenaSnapshot.Key(LastMatch)) == true;
        internal bool HasContinue => _app.Saves.Current?.ContinuePoint != null;
        internal bool HasPendingPosition => _pendingPosition != null;
        internal SaveStatus LastSaveStatus { get; private set; } = SaveStatus.Success;
        internal long? PublishedTick { get; private set; }
        internal double CaptureMilliseconds { get; private set; }
        internal int SnapshotBytes { get; private set; }

        private bool CanCapture => !OnlineMode && Local != null && !HasPendingJump && Local.CanCapture;

        private void ResetSaveState()
        {
            _request = Intent.None;
            _savedTick = Local?.State.Tick ?? 0;
            PublishedTick = null;
            CanDiscard = false;
            _pendingPosition = null;
            _retryPoint = null;
            LastSaveStatus = SaveStatus.Success;
        }

        internal void RequestAutoSave()
        {
            if (Local == null || OnlineMode || _request != Intent.None) { return; }
            _request = Intent.Automatic;
        }

        internal void RequestManualSave()
        {
            if (Local == null || OnlineMode || ExitPending || Loading || _writing) { return; }
            _request = Intent.Manual;
            PumpSaveRequests();
            Changed?.Invoke();
        }

        internal void LeaveAfterSaving()
        {
            if (Local == null || OnlineMode || ExitPending || WaitingForManual || Loading) { return; }
            _request = Intent.Leave;
            CanDiscard = false;
            _leaveDeadline = Time.realtimeSinceStartupAsDouble + 5;
            PumpSaveRequests();
            Changed?.Invoke();
        }

        internal void DiscardAndLeave()
        {
            if (!CanDiscard || SaveBusy || OnlineMode || Local == null) { return; }
            var profile = _app.Saves.Current;
            var target = _retryPoint ?? _pendingPosition;
            if (profile?.UnresolvedCommit != null || (target != null && profile?.DiscardFailed(target) != true))
            { return; }
            Menu();
        }

        private void PumpSaveRequests()
        {
            if (_request == Intent.None || _writing || Loading || Local == null || OnlineMode) { return; }
#if UNITY_EDITOR
            if (!Local.Trials.CanSaveProgress)
            {
                bool leave = _request == Intent.Leave;
                _request = Intent.None;
                LastSaveStatus = SaveStatus.Busy;
                if (leave && !HasFailedPoint && !HasPendingPosition && _app.Saves.Current?.UnresolvedCommit == null)
                { Menu(); }
                return;
            }
#endif
            if (!CanCapture)
            {
                if (_request == Intent.Leave && Time.realtimeSinceStartupAsDouble >= _leaveDeadline)
                {
                    _request = Intent.None;
                    LastSaveStatus = SaveStatus.Busy;
                    CanDiscard = _app.Saves.Current?.UnresolvedCommit == null;
                    Changed?.Invoke();
                }
                return;
            }
            Intent action = _request;
            _request = Intent.None;
            if (action == Intent.Automatic && _savedTick == Local.State.Tick && !HasFailedPoint && !HasPendingPosition)
            {
                Changed?.Invoke();
                return;
            }
            if (action == Intent.Leave && _savedTick == Local.State.Tick && _pendingPosition == null &&
                _app.Saves.Current?.UnresolvedCommit == null && LastSaveStatus == SaveStatus.Success)
            {
                Menu();
                return;
            }
            StartSave(action).AsUniTask().Forget(Debug.LogException);
        }

        /// <summary>Never simulate a step here. A busy caller can retry after the next ordinary step.</summary>
        public Task<SaveStatus> SaveMatchAsync()
        {
            if (SaveBusy || !CanCapture) { return Task.FromResult(SaveStatus.Busy); }
            return StartSave(Intent.Manual);
        }

        internal void ReportBlockedExit(SaveStatus status)
        {
            if (OnlineMode || Local == null) { return; }
            LastSaveStatus = status;
            CanDiscard = status != SaveStatus.OutcomeUnknown && _app.Saves.Current?.UnresolvedCommit == null;
            Changed?.Invoke();
        }

        internal async Task<SaveStatus> SaveBeforeExitAsync()
        {
            await _writer;
            if (this == null || OnlineMode || Local == null) { return SaveStatus.Success; }
#if UNITY_EDITOR
            if (!Local.Trials.CanSaveProgress && !HasFailedPoint && !HasPendingPosition &&
                _app.Saves.Current?.UnresolvedCommit == null) { return SaveStatus.Success; }
#endif
            if (Loading || !CanCapture) { return SaveStatus.Busy; }
            if (_savedTick == Local.State.Tick && !HasPendingPosition && !HasFailedPoint && _request == Intent.None)
            { return LastSaveStatus; }
            if (WaitingForManual && !HasPendingPosition) { _retryPoint ??= LastMatch; }
            _request = Intent.None;
            return await StartSave(Intent.Leave);
        }

        private Task<SaveStatus> StartSave(Intent intent)
        {
            _writing = true;
            _leaving = intent == Intent.Leave;
            _writer = PublishAsync(intent, _navigation);
            Changed?.Invoke();
            return _writer;
        }

        private async Task<SaveStatus> PublishAsync(Intent intent, int generation)
        {
            SaveStatus status;
            try
            {
                ProfileSession? profile = _app.Saves.Current;
                status = SaveStatus.Unavailable;
                if (profile == null && intent != Intent.Automatic)
                {
                    status = await _app.RetryOpenAsync();
                    profile = _app.Saves.Current;
                }
                if (profile != null) { status = await WriteAsync(profile, intent, generation); }
            }
            catch (Exception error)
            {
                Debug.LogWarning("Local match not saved: " + error.Message);
                status = SaveStatus.Unavailable;
            }
            finally { _writing = false; _leaving = false; }
            if (this == null || generation != _navigation || OnlineMode) { return SaveStatus.Closed; }
            LastSaveStatus = status;
            if (intent == Intent.Leave && status == SaveStatus.Success) { Menu(); }
            else
            {
                CanDiscard = intent == Intent.Leave && status != SaveStatus.OutcomeUnknown &&
                    _app.Saves.Current?.UnresolvedCommit == null;
                Changed?.Invoke();
            }
            return status;
        }

        private async Task<SaveStatus> WriteAsync(ProfileSession profile, Intent intent, int generation)
        {
            if (profile.UnresolvedCommit is Guid unresolved)
            {
                var resolved = await profile.ResolveCommitAsync(unresolved);
                if (resolved.Status == SaveStatus.OutcomeUnknown) { return resolved.Status; }
            }
            if (this == null || generation != _navigation || !CanCapture) { return SaveStatus.Busy; }
            if (_pendingPosition != null)
            {
                var status = await SetPositionAsync(profile, _pendingPosition, generation);
                if (status != SaveStatus.Success || intent == Intent.Manual || _savedTick == Local!.State.Tick)
                { return status; }
                if (!CanCapture) { return SaveStatus.Busy; }
            }
            // A later automatic request or departure must settle the failed target first.
            var point = _retryPoint ?? (intent == Intent.Manual ? LastMatch :
                new SavePoint("practice", profile.ContinuePoint?.Id == "auto" ? "previous" : "auto"));
            LocalArenaMatch match = Local!;
            long tick = match.State.Tick;
            var clock = Stopwatch.StartNew();
            byte[] snapshot = match.Capture();
            SaveChange change = profile.Begin(point).Set(ArenaSnapshot, snapshot)
                .Set(Kickoff, match.Seed).Describe("Tick " + tick).ContinueHere();
            CaptureMilliseconds = clock.Elapsed.TotalMilliseconds;
            SnapshotBytes = snapshot.Length;
            _retryPoint = point;
            SaveResult result = point == LastMatch ? await profile.CommitAsync(change) :
                await profile.RequestAutoSave(change).Completion;
            if (result.Status == SaveStatus.OutcomeUnknown) { result = await profile.ResolveCommitAsync(result.CommitId); }
            if (this == null || generation != _navigation || match != Local) { return SaveStatus.Closed; }
            if (result.Succeeded)
            {
                _retryPoint = null;
                PublishedTick = _savedTick = tick;
            }
            return result.Status;
        }

        internal async Task RetryOpenAsync()
        {
            if (SaveBusy || Local != null || OnlineMode || _app.Saves.Current != null ||
                _app.State != SandboxLoadState.Ready) { return; }
            int navigation = _navigation;
            Loading = true;
            Changed?.Invoke();
            try
            {
                var status = await _app.RetryOpenAsync();
                if (this != null && navigation == _navigation) { LastSaveStatus = status; }
            }
            finally
            {
                Loading = false;
                if (this != null && navigation == _navigation) { Changed?.Invoke(); }
            }
        }

        public Task<SaveStatus> ResumeMatchAsync(bool restartAtKickoff = false) =>
            LoadMatchAsync(LastMatch, restartAtKickoff);

        internal Task<SaveStatus> ContinueAsync(bool restartAtKickoff = false) =>
            LoadMatchAsync(_app.Saves.Current?.ContinuePoint ?? LastMatch, restartAtKickoff);

        private async Task<SaveStatus> LoadMatchAsync(SavePoint point, bool restartAtKickoff)
        {
            ProfileSession? session = _app.Saves.Current;
            if (session == null) { return LastSaveStatus = SaveStatus.Unavailable; }
            if (OnlineMode || Local != null || SaveBusy || _app.State != SandboxLoadState.Ready)
            { return SaveStatus.Busy; }
            int navigation = _navigation;
            Loading = true;
            Changed?.Invoke();
            SaveStatus status = SaveStatus.Unavailable;
            try
            {
                PreparedLoad load = await new MigrationPlan(validate: d => d.Has(Kickoff) && d.Has(ArenaSnapshot))
                    .PrepareLoadAsync(session, point);
                var candidate = load.Candidate;
                if (candidate == null) { return status = load.Status; }
                if (!await candidate.IsCurrentAsync() || this == null || !isActiveAndEnabled || navigation != _navigation ||
                    OnlineMode || Local != null || _app.Saves.Current != session || !candidate.IsCurrent ||
                    _app.State != SandboxLoadState.Ready)
                { return status = SaveStatus.Conflict; }

                InstallLocal(new LocalArenaMatch(candidate.Get(Kickoff),
                    restartAtKickoff ? null : candidate.Get(ArenaSnapshot)));
                navigation = _navigation;
                status = SaveStatus.Success;
                if (!restartAtKickoff && session.ContinuePoint?.Prefix != point.Prefix)
                {
                    _pendingPosition = point;
                    status = await SetPositionAsync(session, point, navigation);
                }
                return SaveStatus.Success;
            }
            catch (ProtocolException) { return status = SaveStatus.Incompatible; }
            catch (Exception error)
            {
                Debug.LogWarning("Match restore: " + error.Message);
                status = SaveStatus.Unavailable;
                return Local == null ? status : SaveStatus.Success;
            }
            finally
            {
                Loading = false;
                if (this != null && navigation == _navigation)
                {
                    LastSaveStatus = status;
                    Changed?.Invoke();
                }
            }
        }

        private async Task<SaveStatus> SetPositionAsync(ProfileSession profile, SavePoint point, int generation)
        {
            SaveResult result = await profile.CommitAsync(profile.Begin(point).ContinueHere());
            if (result.Status == SaveStatus.OutcomeUnknown) { result = await profile.ResolveCommitAsync(result.CommitId); }
            if (this == null || generation != _navigation) { return SaveStatus.Closed; }
            if (result.Succeeded) { _pendingPosition = null; }
            return result.Status;
        }
    }
}
