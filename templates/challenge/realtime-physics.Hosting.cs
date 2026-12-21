#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json;
using AiNative.Hosting;
using AiNative.Physics;
using AiNative.Physics.Jolt;

namespace Challenge
{
    internal static class RoundCodec
    {
        public static IReadOnlyList<Type> Types => new[] { typeof(Round), typeof(ChallengeModule), typeof(PhysicsSnapshot), typeof(JoltWorldFactory) };
        public static IReadOnlyList<string> Libraries => new[] { "ainative_jolt" };
        internal static Round Create(int goal) => new Round(goal, new JoltWorldFactory());
        internal static Round Restore(int goal, RoundState state) => new Round(goal, state, new JoltWorldFactory());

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
