#nullable enable
using System;
using System.Text;
using System.Threading.Tasks;
using AiNative.GridGame.Hosting;
using AiNative.Hosting;
using AiNative.Save;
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

        public Task<SaveStatus> SaveTurnAsync(string slot = "story", string point = "manual") =>
            SaveTurnAsync(UiApplication.Player, slot, point);

        internal async Task<SaveStatus> SaveTurnAsync(ProfileSession? session, string slot, string point)
        {
            if (session == null || _turnBusy || !TurnSettled)
            {
                return SaveStatus.Busy;
            }
            var target = new SavePoint(slot, point);
            var snapshot = StateCodec.Encode(Module, Configuration, Session, SaveEnvironment());
            SaveChange change = session.Begin(target).Set(GridUiApplication.Turn, JsonData.CanonicalBytes(snapshot))
                .Describe("Tick " + Session.Tick).ContinueHere();
            _turnBusy = true;
            try
            {
                SaveResult result = await session.CommitAsync(change);
                if (result.Status == SaveStatus.OutcomeUnknown) { result = await session.ResolveCommitAsync(result.CommitId); }
                return result.Status;
            }
            finally { _turnBusy = false; }
        }

        private bool TurnSettled
        {
            get
            {
#if UNITY_EDITOR
                if (TrialControls?.CanSaveProgress != true) { return false; }
#endif
                return isActiveAndEnabled && UIReady && Session != null && !Host.IsFaulted &&
                    Session.Pending == 0 && Frames.PendingCount == 0 && _active == null;
            }
        }

        // 首次提交与稍后的显式重试必须和保存、读档共用互斥，避免安装与续玩指针分属不同对局。
        private bool _turnBusy;

        internal async Task<SaveStatus> RetryPositionAsync(GridTurnLoad load)
        {
            if (_turnBusy) { return SaveStatus.Busy; }
            _turnBusy = true;
            try { return await load.WritePositionAsync(); }
            finally { _turnBusy = false; }
        }

        public Task<GridTurnLoad> LoadTurnAsync(string slot = "story", string point = "manual") =>
            LoadTurnAsync(UiApplication.Player, slot, point);

        internal async Task<GridTurnLoad> LoadTurnAsync(ProfileSession? session, string slot, string point)
        {
            if (session == null || _turnBusy || session.UnresolvedCommit.HasValue || !TurnSettled)
            {
                return new GridTurnLoad(SaveStatus.Busy);
            }
            _turnBusy = true;
            try { return await InstallTurnAsync(session, new SavePoint(slot, point)); }
            finally { _turnBusy = false; }
        }

        private async Task<GridTurnLoad> InstallTurnAsync(ProfileSession session, SavePoint point)
        {
            ProfileSession? active = UiApplication.Player;
            GridHost previous = Session;
            long tick = previous.Tick;
            PreparedLoad result = await new MigrationPlan(validate: data => data.Has(GridUiApplication.Turn))
                .PrepareLoadAsync(session, point);
            LoadCandidate? candidate = result.Candidate;
            if (candidate == null) { return new GridTurnLoad(result.Status); }
            if (this == null || Session != previous || tick != previous.Tick || !candidate.IsCurrent ||
                UiApplication.Player != active || !TurnSettled) { return new GridTurnLoad(SaveStatus.Conflict); }
            try
            {
                SnapshotData snapshot = StateCodec.Read(JsonData.Parse(candidate.Get(GridUiApplication.Turn)), new GameRegistry(Module));
                if (JsonData.Hash(Configuration) != JsonData.Hash(snapshot.Configuration))
                { return new GridTurnLoad(SaveStatus.Incompatible); }
                Install(snapshot.Configuration, () => (GridHost)StateCodec.Restore(snapshot, SaveEnvironment()));
#if UNITY_EDITOR
                BindTrialControls(snapshot.Configuration);
#endif
            }
            catch (ProtocolException) { return new GridTurnLoad(SaveStatus.Incompatible); }
            var load = new GridTurnLoad(this, session, candidate);
            await load.WritePositionAsync();
            return load;
        }
    }
}
