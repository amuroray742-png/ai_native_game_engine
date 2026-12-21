#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using AiNative.PhysicsSandbox;
using AiNative.PhysicsSandbox.Multiplayer.Protocol;

namespace AiNative.Examples.PhysicsPlay
{
    // 电脑和真人一样只提交命令。第 1、13、25…步读取上一步已经公布的球位。
    internal static class ArenaBots
    {
        private const int DecisionInterval = 12;

        internal static IReadOnlyList<ArenaInput> Decide(ArenaView state)
        {
            if (state.OutcomeTick.HasValue || state.Tick % DecisionInterval != 0)
            { return Array.Empty<ArenaInput>(); }

            var commands = new List<ArenaInput>(state.Players.Count - 1);
            foreach (var player in state.Players)
            {
                if (player.Seat == 0 || player.Lives == 0) { continue; }
                Vector2 position = Position(state, player.BodyId);
                Vector2 offset = Vector2.Zero;
                float nearest = float.PositiveInfinity;
                foreach (var other in state.Players)
                {
                    if (other.Seat == player.Seat || other.Lives == 0) { continue; }
                    Vector2 delta = Position(state, other.BodyId) - position;
                    float distanceSquared = delta.LengthSquared();
                    if (distanceSquared >= nearest) { continue; }
                    nearest = distanceSquared;
                    offset = delta;
                }
                float length = offset.Length();
                Vector2 heading = length > 0.00001f ? offset / length : Vector2.Zero;
                SandboxInputFrame.QuantizeStick(heading.X, heading.Y, out int x, out int z);
                bool jump = nearest < 4 && ArenaRules.JumpReady(state.Tick + 1, player.NextJumpTick);
                if (jump || x != player.StickX || z != player.StickZ)
                { commands.Add(new ArenaInput(player.Seat, x, z, jump)); }
            }
            return commands;
        }

        private static Vector2 Position(ArenaView state, ulong id)
        {
            foreach (var body in state.Bodies)
            {
                if (body.Id == id) { return new Vector2(body.Position.X, body.Position.Z); }
            }
            throw new InvalidOperationException("Missing active player ball " + id);
        }
    }
}
