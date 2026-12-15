using System;

namespace AiNative.Localization
{
    /// <summary>CLDR 基数类别。按普通十进制表示选择，保留 decimal 中可见的小数位。</summary>
    public static partial class CardinalRules
    {
        public static string Category(string language, decimal value)
        {
            decimal n = Math.Abs(value);
            decimal i = decimal.Truncate(n);
            int digits = (decimal.GetBits(n)[3] >> 16) & 0xff;
            decimal fraction = n - i;
            for (int j = 0; j < digits; j++)
            { fraction *= 10; }
            decimal trimmed = fraction;
            while (trimmed != 0 && trimmed % 10 == 0)
            { trimmed /= 10; }
            string tag = language.Replace('_', '-').ToLowerInvariant();
            while (true)
            {
                string result = Match(tag, n, i, digits, fraction, trimmed, 0);
                if (result.Length > 0)
                { return result; }
                int dash = tag.LastIndexOf('-');
                if (dash < 0)
                { return "other"; }
                tag = tag.Substring(0, dash);
            }
        }

        private static bool InRange(decimal value, int low, int high) =>
            value >= low && value <= high && value == decimal.Truncate(value);
    }
}
