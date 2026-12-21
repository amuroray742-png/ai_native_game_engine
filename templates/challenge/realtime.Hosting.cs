#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json;
using AiNative.Hosting;

namespace Challenge
{
    internal static class RoundCodec
    {
        public static IReadOnlyList<Type> Types => new[] { typeof(Round), typeof(ChallengeModule) };
        public static IReadOnlyList<string> Libraries => Array.Empty<string>();
        internal static Round Create(int goal) => new Round(goal);
        internal static Round Restore(int goal, RoundState state) => new Round(goal, state);

        public static RoundState Read(JsonElement state, int goal, long processed)
        {
            ProtocolJson.Object(state, "$.state", "position", "remaining", "direction");
            int position = ChallengeModule.Number(state, "position", 0, goal);
            int remaining = ChallengeModule.Number(state, "remaining", 0, Round.Hz * 20);
            int direction = ChallengeModule.Number(state, "direction", -1, 1);
            return new RoundState { Position = position, Remaining = remaining, Direction = direction };
        }

        public static JsonElement Write(RoundState state) => JsonData.Write(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("position", state.Position);
            w.WriteNumber("remaining", state.Remaining);
            w.WriteNumber("direction", state.Direction);
            w.WriteEndObject();
        });
    }
}
