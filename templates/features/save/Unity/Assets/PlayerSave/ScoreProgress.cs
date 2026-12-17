using System;
using System.Globalization;
using System.Text;
using AiNative.Save;

namespace GameClient
{
    public static class ScoreProgress
    {
        public static readonly SaveModule<int> Legacy = Number("points", SaveScope.Point);
        public static readonly SaveModule<int> Score = Number("score", SaveScope.Point);
        public static readonly SaveModule<int> Best = Number("best", SaveScope.Shared);
        public static readonly SaveRegistry Registry = new SaveRegistry(2, ValidScores, Score, Best);

        private static bool ValidScores(ProfileImage image)
        {
            int best = image.Blocks.TryGetValue("shared/best", out var value) ? Best.Decode(value) : -1;
            foreach (var item in image.Blocks)
            {
                if (!item.Key.StartsWith("points/", StringComparison.Ordinal))
                { continue; }
                if (item.Key.EndsWith("/score", StringComparison.Ordinal) && Score.Decode(item.Value) > best)
                { return false; }
                if (item.Key.EndsWith("/points", StringComparison.Ordinal) && Legacy.Decode(item.Value) > best)
                { return false; }
            }
            return true;
        }
        public static readonly MigrationPlan Migration = new MigrationPlan(2,
            d => d.Has(Best) && d.Has(Score) && d.Get(Best) >= d.Get(Score),
            describePoint: d => d.Get(Score).ToString(CultureInfo.InvariantCulture)).KeepProfile(1).Restructure(1, d =>
            {
                d.Set(Score, d.Get(Legacy));
                d.Remove(Legacy);
            });

        private static SaveModule<int> Number(string id, SaveScope scope) =>
            new SaveModule<int>(id, 1, scope,
                n => Encoding.UTF8.GetBytes(n.ToString(CultureInfo.InvariantCulture)),
                bytes => int.Parse(Encoding.UTF8.GetString(bytes), CultureInfo.InvariantCulture), n => n >= 0);

        public static int Highest(ProfileSession session, SavePoint point) =>
            session.Image.Blocks.ContainsKey(Best.Key(point)) ? session.Read(point, Best) : 0;

        public static SaveChange Capture(ProfileSession session, SavePoint point, int score, bool updateContinue = true)
        {
            var change = session.Begin(point).Set(Score, score).Set(Best, Math.Max(score, Highest(session, point)))
                .Describe(score.ToString(CultureInfo.InvariantCulture));
            return updateContinue ? change.ContinueHere() : change;
        }
    }
}
