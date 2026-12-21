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
            ProtocolJson.Object(state, "$.state", "taken", "turns");
            int taken = ChallengeModule.Number(state, "taken", 0, goal);
            int turns = ChallengeModule.Number(state, "turns", (taken + 1) / 2, taken);
            JsonData.Require(turns <= processed, "InvalidState", "$.state.turns");
            return new RoundState { Taken = taken, Turns = turns };
        }

        public static JsonElement Write(RoundState state) => JsonData.Write(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("taken", state.Taken);
            w.WriteNumber("turns", state.Turns);
            w.WriteEndObject();
        });
    }
}
