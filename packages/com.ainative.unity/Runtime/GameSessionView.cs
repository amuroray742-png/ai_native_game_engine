using System;
using System.IO;
using System.Text.Json;
using AiNative.Hosting;
using UnityEngine;

namespace AiNative.Unity
{
    /// <summary>A scene submits game commands and renders observations through the same entry points in both play modes.</summary>
    public abstract class GameSessionView : MonoBehaviour
    {
        public static event Action<GameSessionView> Opening;
        public event Action Closing;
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

        public void StartLocal()
        {
            StopGame();
            var module = Module;
            string path = Path.Combine(Application.streamingAssetsPath, "game.scenario.json");
            var scenario = new GameRegistry(module).ReadScenario(JsonData.Parse(File.ReadAllBytes(path)));
            local = module.Create(scenario.Configuration, 0);
            SetPlaying(true);
            SetInputEnabled(true);
            Present(LocalObservation(), EmptyEvents);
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
                if (local is IPlayerGameInput input) { input.SubmitFor(0, command); }
                else { local.Submit(command); }
                if (local.Timing.TicksPerSecond == 0) { Step(); }
            }
            else { remoteInput?.Invoke(command); }
        }

        protected virtual void Update()
        {
            if (local == null || local.Timing.TicksPerSecond == 0) { return; }
            pendingSteps += Time.unscaledDeltaTime * local.Timing.TicksPerSecond;
            for (int i = 0; i < 4 && pendingSteps >= 1; i++)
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
            if (local is IPlayerGameView view) { events = view.EventsFor(0, events); }
            Present(LocalObservation(), events);
        }

        public void StopGame()
        {
            remoteInput = null;
            local?.Dispose();
            local = null;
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
