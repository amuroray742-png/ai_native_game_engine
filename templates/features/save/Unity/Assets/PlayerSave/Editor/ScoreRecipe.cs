using System;
using System.Collections.Generic;
using System.Globalization;
using AiNative.Save;
using AiNative.Save.Tools;

namespace GameClient
{
    public sealed class ScoreRecipe : ISaveRecipe
    {
        public SaveRegistry Registry => ScoreProgress.Registry;
        public MigrationPlan Migration => ScoreProgress.Migration;
        public IReadOnlyDictionary<string, SaveFieldAttribute> Fields { get; } = new Dictionary<string, SaveFieldAttribute>
        {
            ["score"] = new SaveFieldAttribute("score", FieldAccess.Editable) { Min = 0, Max = int.MaxValue },
            ["best"] = new SaveFieldAttribute("best", FieldAccess.Derived) { Min = 0, Max = int.MaxValue }
        };

        public SaveSchema Schema => SaveSchema.Capture(Registry,
            SaveCode.Scalar(ScoreProgress.Score, Fields["score"]),
            SaveCode.Scalar(ScoreProgress.Best, Fields["best"]));

        public IReadOnlyDictionary<string, int> Inspect(LoadCandidate data) => new Dictionary<string, int>
        {
            ["score"] = data.Get(ScoreProgress.Score),
            ["best"] = data.Get(ScoreProgress.Best)
        };

        public void Set(SaveChange change, ProfileSession session, string field, int value)
        {
            if (field != "score")
            { throw new ArgumentException(nameof(field)); }
            change.Set(ScoreProgress.Score, value).Set(ScoreProgress.Best, Math.Max(value, ScoreProgress.Highest(session, change.Point)))
                .Describe(value.ToString(CultureInfo.InvariantCulture));
        }
    }
}
