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
        public static readonly SaveModule<int> Coins = Number("coins", SaveScope.Shared);
        public static readonly SaveModule<int> Grants = Number("grants", SaveScope.Shared);
        public static readonly SaveRegistry Registry = new SaveRegistry(3, ValidScores, Score, Best, Coins, Grants);
        private const string UpgradeReward = "legacy-bonus";
        private const int Bonus = 10;

        private static bool ValidScores(ProfileImage image)
        {
            int best = image.Blocks.TryGetValue("shared/best", out var value) ? Best.Decode(value) : -1;
            image.Blocks.TryGetValue("@awards/" + UpgradeReward, out var receipt);
            image.Blocks.TryGetValue("shared/coins", out var coins);
            image.Blocks.TryGetValue("shared/grants", out var grants);
            if (receipt != null && (receipt.Version != 1 || receipt.Size != 0 || coins == null))
            { return false; }
            if ((coins == null) != (grants == null))
            { return false; }
            if (coins != null && grants != null &&
                (Coins.Decode(coins) != (receipt != null ? Bonus : 0) || Grants.Decode(grants) != (receipt != null ? 1 : 0)))
            { return false; }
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
        public static readonly MigrationPlan Migration = new MigrationPlan(3,
            d => d.Has(Best) && d.Has(Score) && d.Get(Best) >= d.Get(Score),
            describePoint: d => d.Get(Score).ToString(CultureInfo.InvariantCulture)).KeepProfile(1).Restructure(1, d =>
            {
                d.Set(Score, d.Get(Legacy));
                d.Remove(Legacy);
            }).RestructureProfile(2, d =>
            {
                if (d.Has(Coins) || d.Has(Grants))
                { throw new InvalidOperationException("Unexpected legacy reward data."); }
                d.Set(Coins, 0);
                d.Set(Grants, 0);
            }).Restructure(2, d =>
            {
                // Both old points share one receipt. Only accepting the candidate posts the credit.
                d.CompensateOnce(UpgradeReward, wallet =>
                {
                    wallet.Set(Coins, checked(wallet.Get(Coins) + Bonus));
                    wallet.Set(Grants, checked(wallet.Get(Grants) + 1));
                });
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
