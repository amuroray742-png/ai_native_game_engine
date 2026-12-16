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
            if (session == null || !UIReady || Session == null || Host.IsFaulted ||
                Session.Pending != 0 || Frames.PendingCount != 0 || _active != null)
            {
                return SaveStatus.Busy;
            }
            var target = new SavePoint(slot, point);
            var snapshot = StateCodec.Encode(Module, Configuration, Session, SaveEnvironment());
            SaveChange change = session.Begin(target).Set(GridUiApplication.Turn, JsonData.CanonicalBytes(snapshot))
                .Describe("Tick " + Session.Tick).ContinueHere();
            SaveResult result = await session.CommitAsync(change);
            if (result.Status == SaveStatus.OutcomeUnknown) { result = await session.ResolveCommitAsync(result.CommitId); }
            return result.Status;
        }

        public Task<SaveStatus> LoadTurnAsync(string slot = "story", string point = "manual") =>
            LoadTurnAsync(UiApplication.Player, slot, point);

        internal async Task<SaveStatus> LoadTurnAsync(ProfileSession? session, string slot, string point)
        {
            ProfileSession? active = UiApplication.Player;
            if (session == null || !UIReady || Session == null || Host.IsFaulted || Frames.PendingCount != 0)
            {
                return SaveStatus.Busy;
            }
            GridHost previous = Session;
            long tick = previous.Tick;
            PreparedLoad result = await new MigrationPlan().PrepareLoadAsync(session, new SavePoint(slot, point));
            LoadCandidate? candidate = result.Candidate;
            if (candidate == null) { return result.Status; }
            if (this == null || Session != previous || tick != previous.Tick || !candidate.IsCurrent ||
                UiApplication.Player != active) { return SaveStatus.Conflict; }
            try
            {
                SnapshotData snapshot = StateCodec.Read(JsonData.Parse(candidate.Get(GridUiApplication.Turn)), new GameRegistry(Module));
                if (JsonData.Hash(Configuration) != JsonData.Hash(snapshot.Configuration)) { return SaveStatus.Incompatible; }
                Install(snapshot.Configuration, () => (GridHost)StateCodec.Restore(snapshot, SaveEnvironment()));
#if UNITY_EDITOR
                BindTrialControls(snapshot.Configuration);
#endif
            }
            catch (ProtocolException) { return SaveStatus.Incompatible; }
            SaveResult receipt = await session.CommitAsync(candidate.Accept().ContinueHere());
            if (receipt.Status == SaveStatus.OutcomeUnknown) { receipt = await session.ResolveCommitAsync(receipt.CommitId); }
            return receipt.Status;
        }
    }
}
