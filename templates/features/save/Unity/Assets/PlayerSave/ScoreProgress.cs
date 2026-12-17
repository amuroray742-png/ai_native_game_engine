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
        public static readonly SaveRegistry Registry = new SaveRegistry(2, Score, Best);
        public static readonly MigrationPlan Migration = new MigrationPlan(2,
            d => d.Has(Best) && d.Has(Score) && d.Get(Best) >= d.Get(Score)).KeepProfile(1).Restructure(1, d =>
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
