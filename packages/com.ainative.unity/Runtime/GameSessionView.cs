using System;
using System.IO;
using System.Text.Json;
using AiNative.Hosting;
using UnityEngine;

namespace AiNative.Unity
{
    /// <summary>场景在单机和联机模式下通过相同的入口提交命令和呈现观察。</summary>
    public abstract class GameSessionView : MonoBehaviour
    {
        public static event Action<GameSessionView> Opening;
        public event Action Closing;
        public event Action LocalEnded;
        public bool LocalFinished { get; private set; }
        private static readonly JsonElement EmptyEvents = JsonData.Parse(new byte[] { (byte)'[', (byte)']' });
        private IHostedGame local;
        private Action<JsonElement> remoteInput;
        private double pendingSteps;
        public abstract IGameModule Module { get; }
        protected abstract void Present(JsonElement observation, JsonElement events);
        protected abstract void SetPlaying(bool playing);
        protected virtual void SetInputEnabled(bool enabled) { }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetOpening() => Opening = null;

        protected virtual void Start()
        {
            if (Opening == null) { StartLocal(); }
            else { SetPlaying(false); Opening(this); }
        }

        public Action<Action> BeforeLeavingLocal { get; set; }
        public bool HasLocalInput { get; private set; }
        public bool HasPendingLocalInput => local != null && local.Pending != 0;

        public void LeaveLocal(Action leave)
        {
            if (local != null && BeforeLeavingLocal != null) { BeforeLeavingLocal(leave); }
            else { leave(); }
        }

        public void StartLocal() => LeaveLocal(StartNewLocal);

        private void StartNewLocal()
        {
            StopGame();
            var created = CreateLocalGame();
            try { InstallLocal(created, PrepareLocal(created)); }
            catch
            {
                try { ClearLocal(); }
                finally { created.Dispose(); }
                throw;
            }
        }

        public bool IsLocal => local != null;
        public long LocalGeneration { get; private set; }
        public long LocalRevision { get; private set; }

        /// <summary>Capture only between completed simulation steps, with no pending input.</summary>
        public bool TryCaptureLocal(out JsonElement state)
        {
            state = default;
            if (local == null || local.Pending != 0) { return false; }
            state = local.CaptureGameState();
            return true;
        }

        private bool loading;
        public bool TryPauseForLoad()
        {
            if (local == null || loading || local.Pending != 0 || pendingSteps >= 1) { return false; }
            loading = true;
            SetInputEnabled(false);
            return true;
        }

        public void EndLoad(long generation)
        {
            if (local == null || generation != LocalGeneration || !loading) { return; }
            loading = false;
            SetInputEnabled(!LocalFinished);
        }

        public bool TryCaptureSnapshot(HostEnvironment environment, out JsonElement snapshot)
        {
            snapshot = default;
            // A paused owner may capture the outgoing game before installing a replacement.
            if (local == null || local.Pending != 0 || pendingSteps >= 1) { return false; }
            snapshot = StateCodec.Encode(Module, LocalConfiguration, local, environment);
            return true;
        }

        /// <summary>The caller owns the candidate until this returns true.</summary>
        public bool ReplaceLocal(IHostedGame candidate)
        {
            if (local == null || candidate == local || candidate == null) { return false; }
            JsonElement first = PrepareLocal(candidate);
            IHostedGame previous = local;
            local = null;
            try
            {
                previous.Dispose();
                pendingSteps = 0;
                LocalFinished = false;
                InstallLocal(candidate, first);
                return true;
            }
            catch
            {
                ClearLocal();
                throw;
            }
        }

        private JsonElement PrepareLocal(IHostedGame game)
        {
            ConfigureLocal(game);
            return game is IPlayerGameView view ? view.ObserveFor(0) : game.Observe();
        }

        private void InstallLocal(IHostedGame game, JsonElement first)
        {
            loading = false;
            LocalGeneration++;
            HasLocalInput = false;
            LocalRevision = 0;
            local = game;
            SetPlaying(true);
            SetInputEnabled(true);
            Present(first, EmptyEvents);
            CheckCompletion();
        }

        protected virtual void ConfigureLocal(IHostedGame game) { }
        public JsonElement LocalConfiguration { get; private set; }

        protected virtual IHostedGame CreateLocalGame()
        {
            var module = Module;
            string path = Path.Combine(Application.streamingAssetsPath, "Config", "game.scenario.json");
            if (!File.Exists(path)) { path = Path.Combine(Application.streamingAssetsPath, "game.scenario.json"); }
            var scenario = new GameRegistry(module).ReadScenario(JsonData.Parse(File.ReadAllBytes(path)));
            LocalConfiguration = scenario.Configuration;
            return module.Create(LocalConfiguration, 0);
        }

        public void StartRemote(Action<JsonElement> input)
        {
            StopGame();
            remoteInput = input ?? throw new ArgumentNullException(nameof(input));
            SetPlaying(true);
        }

        public void ShowRemote(JsonElement observation, JsonElement events) => Present(observation, events);
        public void ShowRemotePreview(JsonElement observation) => Present(observation, EmptyEvents);
        public void EnableRemoteInput(bool enabled) => SetInputEnabled(enabled);

        protected void Submit(JsonElement command)
        {
            if (local != null)
            {
                if (LocalFinished || loading) { return; }
                HasLocalInput = true;
                if (local is IPlayerGameInput input) { input.SubmitFor(0, command); }
                else { local.Submit(command); }
                if (local.Timing.TicksPerSecond == 0) { Step(); }
            }
            else { remoteInput?.Invoke(command); }
        }

        protected virtual void Update() => AdvanceLocal(Time.unscaledDeltaTime);

        protected void AdvanceLocal(double deltaSeconds)
        {
            if (local == null || loading || LocalFinished || local.Timing.TicksPerSecond == 0) { return; }
            pendingSteps += deltaSeconds * local.Timing.TicksPerSecond;
            for (int i = 0; i < 4 && pendingSteps >= 1 && local != null && !LocalFinished; i++)
            {
                pendingSteps--;
                Step();
            }
        }

        private JsonElement LocalObservation() =>
            local is IPlayerGameView view ? view.ObserveFor(0) : local.Observe();

        private void Step()
        {
            var events = local.Advance().GetProperty("events");
            LocalRevision++;
            if (local is IPlayerGameView view) { events = view.EventsFor(0, events); }
            Present(LocalObservation(), events);
            CheckCompletion();
        }

        private void CheckCompletion()
        {
            if (local is IGameCompletion completed && completed.IsFinished)
            {
                // Terminal games never consume accumulated time. Pending input still blocks capture.
                pendingSteps = 0;
                LocalFinished = true;
                SetInputEnabled(false);
                LocalEnded?.Invoke();
            }
        }

        public void StopGame()
        {
            remoteInput = null;
            IHostedGame previous = local;
            try { ClearLocal(); }
            finally { previous?.Dispose(); }
        }

        private void ClearLocal()
        {
            loading = false;
            local = null;
            LocalFinished = false;
            pendingSteps = 0;
            SetPlaying(false);
        }

        protected virtual void OnDestroy()
        {
            Closing?.Invoke();
            local?.Dispose();
        }
    }
}
