using System;
using System.Collections.Generic;
using System.Text.Json;
using AiNative.Core;
using AiNative.Hosting;
using AiNative.Physics;
using AiNative.Physics.Jolt;
using System.Numerics;

namespace Challenge
{
    public sealed class Round : IGameSimulation<Choice, Board, RoundState>
    {
        public const string Id = "puck-rush", Objective = "Push the puck to the right gate", Left = "Brake", Right = "Push";
        public const int Hz = 60;
        public static IReadOnlyList<Type> Types => new[] { typeof(Round), typeof(PhysicsSnapshot), typeof(JoltWorldFactory) };
        public static IReadOnlyList<string> Libraries => new[] { "ainative_jolt" };
        private readonly int _goal;
        private readonly IPhysicsWorld _world;
        private int _remaining = Hz * 20;
        private int _centimetres;

        public Round(int goal)
        {
            _goal = goal;
            _world = new JoltWorldFactory().Create();
            try
            {
                _world.Add(new BodyDefinition(1, ShapeKind.Box, false, new Vector3(60, 1, 4), new Vector3(0, -1, 0), Quaternion.Identity));
                _world.Add(new BodyDefinition(2, ShapeKind.Sphere, true, new Vector3(.4f), new Vector3(0, .45f, 0), Quaternion.Identity));
            }
            catch { _world.Dispose(); throw; }
        }

        public Round(int goal, RoundState state)
        {
            _goal = goal;
            _remaining = state.Remaining;
            _world = new JoltWorldFactory().Restore(state.Physics);
            try { ReadPosition(); }
            catch { _world.Dispose(); throw; }
        }

        private void ReadPosition()
        {
            var bodies = _world.GetBodies();
            if (bodies.Count != 2 || bodies[0].Id != 1 || bodies[0].Dynamic || bodies[1].Id != 2 || !bodies[1].Dynamic)
            { throw new ArgumentException("Expected the track and the puck."); }
            _centimetres = checked((int)Math.Round(bodies[1].Position.X * 100));
        }

        private string Result => _centimetres >= _goal * 100 ? "Gate reached" :
            _remaining == 0 || _centimetres < -1500 ? "Out of play" : "";

        public CommandResult Execute(Choice command, DeterministicRandom random)
        {
            if (Result.Length > 0) { return CommandResult.Rejected("Finished"); }
            _world.ApplyImpulse(2, new Vector3(command.Right ? 4 : -4, 0, 0));
            return CommandResult.Accepted();
        }

        public IReadOnlyList<GameEvent> Advance(StepContext context)
        {
            if (Result.Length == 0)
            {
                _world.Step(context.Timing.DeltaSeconds);
                ReadPosition();
                _remaining--;
            }
            return Array.Empty<GameEvent>();
        }

        public Board GetState() => new Board(_centimetres, _goal * 100, _remaining, 0, Result);

        public RoundState ExportState() => new RoundState { Remaining = _remaining, Physics = _world.Capture() };
        public void Dispose() => _world.Dispose();
    }

    public struct RoundState
    {
        public int Remaining;
        public PhysicsSnapshot Physics;
    }

    internal static class RoundCodec
    {
        private static PhysicsSnapshot ReadPhysics(JsonElement state)
        {
            if (state.GetProperty("physics").ValueKind != JsonValueKind.String ||
                !state.GetProperty("physics").TryGetBytesFromBase64(out var bytes) || bytes.Length == 0)
            { throw new ProtocolException("InvalidState", "Invalid physics bytes.", "$.state.physics"); }
            return new PhysicsSnapshot(JoltWorldFactory.Identity, bytes);
        }

        public static RoundState Read(JsonElement state, int goal, long processed)
        {
            ProtocolJson.Object(state, "$.state", "remaining", "physics");
            int remaining = ChallengeModule.Number(state, "remaining", 0, Round.Hz * 20);
            PhysicsSnapshot physics;
            try
            {
                physics = ReadPhysics(state);
                new JoltWorldFactory().ValidateSnapshot(physics);
            }
            catch (Exception e) when (e is ArgumentException || e is InvalidOperationException)
            { throw new ProtocolException("InvalidState", "Invalid physics snapshot.", "$.state.physics", e); }
            return new RoundState { Remaining = remaining, Physics = physics };
        }

        public static JsonElement Write(RoundState state) => JsonData.Write(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("remaining", state.Remaining);
            w.WriteBase64String("physics", state.Physics.GetData());
            w.WriteEndObject();
        });
    }
}
