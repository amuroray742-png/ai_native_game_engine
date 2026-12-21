using System;
using System.Globalization;
using System.Linq;
using System.Text;

namespace AiNative.Save
{
    public sealed partial class SaveChange
    {
        private readonly bool _backup;

        internal void Rename(string displayName)
        {
            EnsureMutable();
            _operations["@display"] = 0;
            if (string.IsNullOrWhiteSpace(displayName) || displayName.Length > 80 || displayName.Any(char.IsControl))
            {
                Status = SaveStatus.Invalid;
                return;
            }
            _blocks["@display"] = new SaveBlock(1, Encoding.UTF8.GetBytes(displayName.Trim()));
        }

        public SaveChange Recycle(DateTimeOffset now, int days = 7) => Recycle(Point.Prefix, now, days);

        internal void RecycleSlot(DateTimeOffset now, int days) => Recycle("points/" + Point.Slot + "/", now, days);

        private SaveChange Recycle(string target, DateTimeOffset now, int days)
        {
            EnsureMutable();
            _operations[target + "@recycle"] = 0;
            if (days < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(days));
            }
            string prefix = "trash/" + now.AddDays(days).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) + "/";
            string[] keys = _blocks.Keys.Where(k => k.StartsWith(target, StringComparison.Ordinal)).ToArray();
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
            if (_blocks.TryGetValue("@continue", out SaveBlock last) && Encoding.UTF8.GetString(last.CopyBytes()).StartsWith(target, StringComparison.Ordinal))
            {
                _blocks.Remove("@continue");
            }
            return this;
        }

        public SaveChange RestoreRecycled(long expiryUnixSeconds)
        {
            EnsureMutable();
            _operations[Point.Prefix + "@restore/" + expiryUnixSeconds.ToString(CultureInfo.InvariantCulture)] = 0;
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
            _operations["@purge"] = now.ToUnixTimeSeconds();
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
