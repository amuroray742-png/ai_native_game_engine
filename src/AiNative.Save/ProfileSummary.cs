using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace AiNative.Save
{
    public sealed class ProfileSummary
    {
        public string Id { get; }
        public string DisplayName { get; }
        public Guid CommitId { get; }
        public IReadOnlyList<PointSummary> Points { get; }
        public SaveStatus Status { get; }

        public ProfileSummary(string id, SaveStatus status, Guid commitId, IReadOnlyDictionary<string, SaveBlock> metadata)
        {
            Id = SaveId.Check(id);
            Status = status;
            CommitId = commitId;
            DisplayName = Name(id, metadata);
            Points = PointSummary.List(metadata);
        }

        internal static string Name(string id, IReadOnlyDictionary<string, SaveBlock> blocks) =>
            blocks.TryGetValue("@display", out SaveBlock block) ? Encoding.UTF8.GetString(block.CopyBytes()) : id;
    }

    public sealed class PointSummary
    {
        public SavePoint Point { get; }
        public const int MaxUtf8Bytes = 4096;
        public string Text { get; }
        public bool HasText => Text.Length != 0;

        internal static SaveBlock Encode(string text)
        {
            if (Encoding.UTF8.GetByteCount(text) > MaxUtf8Bytes)
            { throw new ArgumentException("Point summary exceeds the UTF-8 byte limit.", nameof(text)); }
            return new SaveBlock(1, Encoding.UTF8.GetBytes(text));
        }
        public int StructureVersion { get; }
        public DateTimeOffset? CreatedUtc { get; }
        public DateTimeOffset? UpdatedUtc { get; }

        private PointSummary(SavePoint point, SaveBlock summary, IReadOnlyDictionary<string, SaveBlock> blocks)
        {
            Point = point;
            Text = Encoding.UTF8.GetString(summary.CopyBytes());
            StructureVersion = blocks.TryGetValue(point.Prefix + "@structure", out var version) ? version.Version : 1;
            CreatedUtc = Time(blocks, point.Prefix + "@created");
            UpdatedUtc = Time(blocks, point.Prefix + "@updated");
        }

        private static DateTimeOffset? Time(IReadOnlyDictionary<string, SaveBlock> blocks, string key)
        {
            if (blocks.TryGetValue(key, out var value) && long.TryParse(Encoding.ASCII.GetString(value.CopyBytes()),
                NumberStyles.None, CultureInfo.InvariantCulture, out long ms) && ms <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(ms);
            }
            return null;
        }

        internal static IReadOnlyList<PointSummary> List(IReadOnlyDictionary<string, SaveBlock> blocks)
        {
            var points = new List<PointSummary>();
            foreach (var entry in blocks)
            {
                if (entry.Key.StartsWith("points/", StringComparison.Ordinal) && entry.Key.EndsWith("/@summary", StringComparison.Ordinal))
                {
                    string[] parts = entry.Key.Split('/');
                    if (parts.Length != 4)
                    { throw new InvalidDataException("Invalid point summary key."); }
                    try
                    { points.Add(new PointSummary(new SavePoint(parts[1], parts[2]), entry.Value, blocks)); }
                    catch (ArgumentException error) { throw new InvalidDataException("Invalid point ID.", error); }
                }
            }
            return points.OrderByDescending(p => p.UpdatedUtc).ThenBy(p => p.Point.Prefix, StringComparer.Ordinal).ToArray();
        }
    }

    public sealed class SaveSlot
    {
        public ProfileSession Profile { get; }
        public string Id { get; }
        public Guid SessionId { get; } = Guid.NewGuid();

        internal SaveSlot(ProfileSession profile, string id)
        {
            Profile = profile;
            Id = id;
        }

        public SavePoint Point(string id) => new SavePoint(Id, id);
        public IReadOnlyList<PointSummary> Points => Profile.ListPoints().Where(p => p.Point.Slot == Id).ToArray();

        public SavePoint NextAuto(int count = 3, SavePoint? protect = null, bool preserveContinue = false)
        {
            if (count < 1 || count > 100)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }
            var points = Points.ToDictionary(p => p.Point.Id);
            var ring = Enumerable.Range(0, count).Select(i => "auto-" + i.ToString(CultureInfo.InvariantCulture));
            var available = ring.Where(id => protect == null || protect.Slot != Id || protect.Id != id);
            var current = preserveContinue ? Profile.ContinuePoint : null;
            if (current != null && current.Slot == Id)
            { available = available.Where(id => id != current.Id); }
            if (!available.Any())
            { throw new InvalidOperationException("The only point is protected."); }
            return Point(available.OrderBy(k => points.TryGetValue(k, out var p) ? p.UpdatedUtc ?? DateTimeOffset.MinValue :
                DateTimeOffset.MinValue).ThenBy(k => points.ContainsKey(k)).First());
        }

        public Task<SaveResult> RecycleAsync(DateTimeOffset now, int days = 7)
        {
            var change = Profile.Begin(Point("slot"));
            change.RecycleSlot(now, days);
            return Profile.CommitAsync(change);
        }
    }
}
