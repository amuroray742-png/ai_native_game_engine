#nullable enable
using System;
using System.Collections.Generic;
using AiNative.Core;
using AiNative.Physics;
using System.Numerics;

namespace Challenge
{
    public sealed class Round : IGameSimulation<Choice, Board, RoundState>
    {
        public const string Id = "puck-rush", Objective = "Push the puck to the right gate", Left = "Brake", Right = "Push";
        public const int Hz = 60;
        private readonly int _goal;
        private readonly IPhysicsWorld _world;
        private int _remaining = Hz * 20;
        private int _centimetres;

        public Round(int goal, IPhysicsWorldFactory factory)
        {
            _goal = goal;
            _world = factory.Create();
            try
            {
                _world.Add(new BodyDefinition(1, ShapeKind.Box, false, new Vector3(60, 1, 4), new Vector3(0, -1, 0), Quaternion.Identity));
                _world.Add(new BodyDefinition(2, ShapeKind.Sphere, true, new Vector3(.4f), new Vector3(0, .45f, 0), Quaternion.Identity));
            }
            catch { _world.Dispose(); throw; }
        }

        public Round(int goal, RoundState state, IPhysicsWorldFactory factory)
        {
            _goal = goal;
            _remaining = state.Remaining;
            _world = factory.Restore(state.Physics);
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
}
