using System;
using System.Text.Json;
using AiNative.Unity.Multiplayer;
using Cysharp.Threading.Tasks;

namespace GameRooms
{
    internal interface IRoomPreview : IDisposable
    {
        bool CanSubmit { get; }
        int FrameForwardSteps { get; }
        int FrameReplaySteps { get; }
        void SetPredictionEnabled(bool enabled);
        UniTask SubmitAsync(JsonElement input);
        bool Advance(long targetTick);
        JsonElement Observation(JsonElement authoritative);
    }

    internal sealed class RoomPreview<TWorld> : IRoomPreview where TWorld : class, IDisposable
    {
        private readonly PredictedRoom<TWorld> room;
        private readonly Func<TWorld, JsonElement> observe;
        private TWorld displayed;
        private long displayedTick;

        internal RoomPreview(JsonRoomSession session, Func<JsonElement, TWorld> restore, Action<TWorld, JsonElement> apply,
            Action<TWorld> step, Func<TWorld, JsonElement> observe, int maximumStepsPerFrame)
        {
            this.observe = observe ?? throw new ArgumentNullException(nameof(observe));
            room = new PredictedRoom<TWorld>(session, restore, apply, step, maximumLead: 24, maximumStepsPerFrame: maximumStepsPerFrame);
        }

        public bool CanSubmit => room.CanSubmit;
        public int FrameForwardSteps => room.Simulation.FrameForwardSteps;
        public int FrameReplaySteps => room.Simulation.FrameReplaySteps;
        public void SetPredictionEnabled(bool enabled) => room.Simulation.SetEnabled(enabled);
        public UniTask SubmitAsync(JsonElement input) => room.SubmitAsync(input);

        public bool Advance(long targetTick)
        {
            room.Simulation.AdvanceTo(targetTick);
            return displayed != room.Simulation.World || (displayed != null && displayedTick != room.Simulation.Tick);
        }

        public JsonElement Observation(JsonElement authoritative)
        {
            displayed = room.Simulation.World;
            displayedTick = room.Simulation.Tick;
            return displayed == null ? authoritative : observe(displayed);
        }

        public void Dispose() => room.Dispose();
    }
}
