#nullable enable
using System;
using System.Text;
using System.Threading.Tasks;
using AiNative.Hosting;
using AiNative.Save;
using UnityEngine;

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

        /// <summary>Only a settled local step may be captured. Saving never drains or advances input.</summary>
        public async Task<SaveStatus> SaveMatchAsync()
        {
            ProfileSession? session = _app.Saves.Current;
            if (OnlineMode || Local == null || session == null || _jumpQueued || Devices.Player.Buffer.Pending(GameActions.Jump) != 0 || !Local.CanCapture)
            {
                return SaveStatus.Busy;
            }
            SaveChange change = session.Begin(LastMatch).Set(ArenaSnapshot, Local.Capture())
                .Set(Kickoff, Local.Seed).Describe("Tick " + Local.State.Tick).ContinueHere();
            SaveResult result = await session.CommitAsync(change);
            if (result.Status == SaveStatus.OutcomeUnknown) { result = await session.ResolveCommitAsync(result.CommitId); }
            return result.Status;
        }

        /// <summary>At the local menu, explicitly choose exact restoration or a fresh kickoff with the saved seed.</summary>
        public async Task<SaveStatus> ResumeMatchAsync(bool restartAtKickoff = false)
        {
            ProfileSession? session = _app.Saves.Current;
            if (session == null || OnlineMode || Local != null || _app.State != SandboxLoadState.Ready)
            {
                return SaveStatus.Busy;
            }
            int navigation = _navigation;
            PreparedLoad load = await new MigrationPlan(validate: d => d.Has(Kickoff) && d.Has(ArenaSnapshot))
                .PrepareLoadAsync(session, LastMatch);
            if (load.Candidate == null) { return load.Status; }
            if (this == null || !isActiveAndEnabled || navigation != _navigation || OnlineMode || Local != null ||
                _app.Saves.Current != session || !load.Candidate.IsCurrent || _app.State != SandboxLoadState.Ready)
            {
                return SaveStatus.Conflict;
            }
            var candidate = load.Candidate;
            try
            {
                InstallLocal(new LocalArenaMatch(candidate.Get(Kickoff),
                    restartAtKickoff ? null : candidate.Get(ArenaSnapshot)));
                return SaveStatus.Success;
            }
            catch (ProtocolException) { return SaveStatus.Incompatible; }
        }
    }
}
