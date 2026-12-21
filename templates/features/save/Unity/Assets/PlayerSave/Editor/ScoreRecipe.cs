using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using AiNative.Save;
using AiNative.Save.Tools;

namespace GameClient
{
    public sealed class ScoreRecipe : ISaveRecipe
    {
        public SaveRegistry Registry => ScoreProgress.Registry;
        public MigrationPlan Migration => ScoreProgress.Migration;
        public SaveSchema Schema { get; } = SaveSchema.Capture(ScoreProgress.Registry,
            SaveCode.Scalar(ScoreProgress.Score, new SaveFieldAttribute("score", FieldAccess.Editable) { Min = 0, Max = int.MaxValue }),
            SaveCode.Scalar(ScoreProgress.Coins, new SaveFieldAttribute("coins", FieldAccess.ReadOnly) { Min = 0, Max = 10 }),
            SaveCode.Scalar(ScoreProgress.Grants, new SaveFieldAttribute("grants", FieldAccess.ReadOnly) { Min = 0, Max = 1 }),
            SaveCode.Scalar(ScoreProgress.Best, new SaveFieldAttribute("best", FieldAccess.Derived) { Min = 0, Max = int.MaxValue }));
        public IReadOnlyList<string> Operations { get; } = new[] { "addPoint" };

        public IReadOnlyDictionary<string, object> Inspect(LoadCandidate data) => new Dictionary<string, object>
        {
            ["score"] = data.Get(ScoreProgress.Score),
            ["best"] = data.Get(ScoreProgress.Best),
            ["coins"] = data.Has(ScoreProgress.Coins) ? data.Get(ScoreProgress.Coins) : 0,
            ["grants"] = data.Has(ScoreProgress.Grants) ? data.Get(ScoreProgress.Grants) : 0
        };

        public void Operate(SaveChange change, ProfileSession session, LoadCandidate current, string operation, JsonElement input)
        {
            if (operation != "addPoint" || input.ValueKind != JsonValueKind.Undefined)
            { throw new ArgumentException(nameof(operation)); }
            Write(change, checked(current.Get(ScoreProgress.Score) + 1), current.Get(ScoreProgress.Best));
        }

        public void Set(SaveChange change, ProfileSession session, string field, JsonElement value)
        {
            if (field != "score")
            { throw new ArgumentException(nameof(field)); }
            Write(change, value.GetInt32(), ScoreProgress.Highest(session, change.Point));
        }

        private static void Write(SaveChange change, int score, int best)
        {
            change.Set(ScoreProgress.Score, score).Set(ScoreProgress.Best, Math.Max(score, best))
                .Describe(score.ToString(CultureInfo.InvariantCulture));
        }
    }
}
