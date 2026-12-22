using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using AiNative.Hosting;
using UnityEngine;

namespace AiNative.Unity
{
    /// <summary>场景在单机和联机模式下通过相同的入口提交命令和呈现观察。</summary>
    public abstract class GameSessionView : MonoBehaviour
    {
        public event Action Closing;
        public event Action LocalEnded;
        public bool LocalFinished { get; private set; }
        private static readonly JsonElement EmptyEvents = JsonData.Parse(new byte[] { (byte)'[', (byte)']' });
        private IHostedGame local;
        private Action<JsonElement> remoteInput;
        private readonly FixedStepDriver clock = new FixedStepDriver();
        private bool faulted;
        public abstract IGameModule Module { get; }
        protected abstract void Present(JsonElement observation, JsonElement events);
        protected abstract void SetPlaying(bool playing);
        protected virtual void SetInputEnabled(bool enabled) { }

        /// <summary>独立视图默认开始单机。需要应用服务的场景覆写此入口，显式交给游戏装配。</summary>
        protected virtual void Start() => StartLocal();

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
            InstallLocal(created, PrepareLocal(created));
        }

        public bool IsLocal => local != null;
        public bool LocalFaulted => local != null && faulted;
        /// <summary>包括只保存关卡配置的宿主，也必须在健康的步间边界保存。</summary>
        public bool CanSaveLocal => CanCaptureLocal && !loading;
        // A load can pause input while the outgoing game is saved before replacement.
        public bool CanCaptureLocal => local != null && !faulted && local.Pending == 0 && !clock.HasBacklog;
        public long LocalGeneration { get; private set; }
        public long LocalRevision { get; private set; }

        /// <summary>Capture only between completed simulation steps, with no pending input.</summary>
        public bool TryCaptureLocal(out JsonElement state)
        {
            state = default;
            if (!CanCaptureLocal) { return false; }
            state = local.CaptureGameState();
            return true;
        }

        private bool loading;
        public bool TryPauseForLoad()
        {
            if (!CanSaveLocal) { return false; }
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
            if (!CanCaptureLocal) { return false; }
            snapshot = StateCodec.Encode(Module, LocalConfiguration, local, environment);
            return true;
        }

        /// <summary>返回 false 时调用方仍持有候选局。接收后由视图安装或在失败时释放。</summary>
        public bool ReplaceLocal(IHostedGame candidate)
        {
            clock.EnsureBetweenSteps();
            if (local == null || candidate == local || candidate == null) { return false; }
            JsonElement first = PrepareLocal(candidate);
            IHostedGame previous = local;
            local = null;
            try { previous.Dispose(); }
            catch (Exception previousFailure)
            {
                clock.Reset();
                var failures = new List<Exception> { previousFailure };
                try { candidate.Dispose(); }
                catch (Exception cleanup) { failures.Add(cleanup); }
                try { SetPlaying(false); }
                catch (Exception cleanup) { failures.Add(cleanup); }
                if (failures.Count > 1) { throw new AggregateException(failures); }
                throw;
            }
            InstallLocal(candidate, first);
            return true;
        }

        private JsonElement PrepareLocal(IHostedGame game)
        {
            try
            {
                ConfigureLocal(game);
                return game is IPlayerGameView view ? view.ObserveFor(0) : game.Observe();
            }
            catch (Exception preparation)
            {
                try { game.Dispose(); }
                catch (Exception cleanup) { throw new AggregateException(preparation, cleanup); }
                throw;
            }
        }

        private void InstallLocal(IHostedGame game, JsonElement first)
        {
            try { ActivateLocal(game, first); }
            catch (Exception error) when (local == game)
            {
                try { StopGame(); }
                catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                throw;
            }
        }

        private void ActivateLocal(IHostedGame game, JsonElement first)
        {
            clock.Reset();
            faulted = false;
            LocalFinished = false;
            loading = false;
            LocalGeneration++;
            HasLocalInput = false;
            LocalRevision = 0;
            local = game;
            SetPlaying(true);
            if (local != game) { return; }
            SetInputEnabled(true);
            if (local != game) { return; }
            LocalFinished = game is IGameCompletion completed && completed.IsFinished;
            PresentLocal(game, first, EmptyEvents);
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
                if (faulted || LocalFinished || loading) { return; }
                clock.EnsureOutsideFrame();
                HasLocalInput = true;
                if (local is IPlayerGameInput input) { input.SubmitFor(0, command); }
                else { local.Submit(command); }
                if (local.Timing.TicksPerSecond == 0)
                {
                    using var manual = clock.BeginFrame(0, 0, false);
                    Step(null);
                }
            }
            else { remoteInput?.Invoke(command); }
        }

        protected virtual void Update() => AdvanceLocal(Time.unscaledDeltaTime);

        protected void AdvanceLocal(double deltaSeconds)
        {
            if (local == null || faulted || LocalFinished || local.Timing.TicksPerSecond == 0) { return; }
            using var batch = clock.BeginFrame(deltaSeconds, local.Timing.TicksPerSecond, loading);
            while (!loading && !LocalFinished && batch.TryBeginStep())
            {
                Step(batch);
            }
        }

        private void Step(FixedStepDriver.Frame? batch)
        {
            var game = local;
            JsonElement observation;
            JsonElement events;
            try
            {
                var result = game.Advance();
                batch?.Commit();
                LocalRevision++;
                LocalFinished = game is IGameCompletion completed && completed.IsFinished;
                // 终局不会再有下一步。未使用的时间不得永久阻塞保存和读档。
                if (LocalFinished) { clock.Reset(); }
                events = result.GetProperty("events");
                if (game is IPlayerGameView view) { events = view.EventsFor(0, events); }
                observation = game is IPlayerGameView player ? player.ObserveFor(0) : game.Observe();
            }
            catch (Exception failure)
            {
                // HostedGame 的观察编码失败也会使运行时故障。纯显示回调在此边界之外。
                faulted = true;
                if (LocalFinished) { NotifyCompletion(game, failure); }
                throw;
            }
            PresentLocal(game, observation, events);
        }

        private void PresentLocal(IHostedGame game, JsonElement observation, JsonElement events)
        {
            try { Present(observation, events); }
            catch (Exception display) when (local == game && LocalFinished)
            {
                NotifyCompletion(game, display);
                throw;
            }
            if (local == game && LocalFinished) { NotifyCompletion(game); }
        }

        private void NotifyCompletion(IHostedGame game, Exception original = null)
        {
            try
            {
                SetInputEnabled(false);
                var listeners = LocalEnded;
                if (listeners == null) { return; }
                foreach (Action listener in listeners.GetInvocationList())
                {
                    if (local != game) { break; }
                    listener();
                }
            }
            catch (Exception cleanup) when (original != null) { throw new AggregateException(original, cleanup); }
        }

        public void StopGame()
        {
            clock.EnsureBetweenSteps();
            remoteInput = null;
            var previous = local;
            local = null;
            LocalFinished = false;
            loading = false;
            clock.Reset();
            try { previous?.Dispose(); }
            catch (Exception disposal)
            {
                try { SetPlaying(false); }
                catch (Exception cleanup) { throw new AggregateException(disposal, cleanup); }
                throw;
            }
            SetPlaying(false);
        }

        protected virtual void OnDestroy()
        {
            var failures = new List<Exception>();
            if (Closing != null)
            {
                foreach (Action release in Closing.GetInvocationList())
                {
                    try { release(); }
                    catch (Exception failure) { failures.Add(failure); }
                }
            }
            clock.Reset();
            var previous = local;
            local = null;
            try { previous?.Dispose(); }
            catch (Exception failure) { failures.Add(failure); }
            if (failures.Count == 1) { ExceptionDispatchInfo.Capture(failures[0]).Throw(); }
            if (failures.Count > 1) { throw new AggregateException(failures); }
        }
    }
}
