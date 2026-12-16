using System;
using System.Globalization;
using System.Linq;
using System.Text;

namespace AiNative.Save
{
    public sealed partial class SaveChange
    {
        private readonly bool _backup;

        public SaveChange Recycle(DateTimeOffset now, int days = 7)
        {
            EnsureMutable();
            _management = true;
            if (days < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(days));
            }
            string prefix = "trash/" + now.AddDays(days).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) + "/";
            string[] keys = _blocks.Keys.Where(k => k.StartsWith(Point.Prefix, StringComparison.Ordinal)).ToArray();
            if (keys.Length == 0 || keys.Any(k => _blocks.ContainsKey(prefix + k)))
            {
                Status = SaveStatus.Conflict;
                return this;
            }
            foreach (string key in keys)
            {
                _blocks.Add(prefix + key, _blocks[key]);
                _blocks.Remove(key);
            }
            if (_blocks.TryGetValue("@continue", out SaveBlock last) && Encoding.UTF8.GetString(last.CopyBytes()) == Point.Prefix)
            {
                _blocks.Remove("@continue");
            }
            return this;
        }

        public SaveChange RestoreRecycled(long expiryUnixSeconds)
        {
            EnsureMutable();
            _management = true;
            string prefix = "trash/" + expiryUnixSeconds.ToString(CultureInfo.InvariantCulture) + "/";
            string[] keys = _blocks.Keys.Where(k => k.StartsWith(prefix + Point.Prefix, StringComparison.Ordinal)).ToArray();
            if (keys.Length == 0 || _blocks.Keys.Any(k => k.StartsWith(Point.Prefix, StringComparison.Ordinal)))
            {
                Status = SaveStatus.Conflict;
                return this;
            }
            foreach (string key in keys)
            {
                _blocks.Add(key.Substring(prefix.Length), _blocks[key]);
                _blocks.Remove(key);
            }
            return this;
        }

        public SaveChange PurgeExpired(DateTimeOffset now)
        {
            EnsureMutable();
            _management = true;
            RemoveExpired(now);
            return this;
        }

        private void RemoveExpired(DateTimeOffset now)
        {
            foreach (string key in _blocks.Keys.Where(k => k.StartsWith("trash/", StringComparison.Ordinal)).ToArray())
            {
                if (long.TryParse(key.Split('/')[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long expiry)
                    && expiry <= now.ToUnixTimeSeconds())
                {
                    _blocks.Remove(key);
                }
            }
        }
    }
}
