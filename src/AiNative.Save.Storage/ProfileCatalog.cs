using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace AiNative.Save.Storage
{
    public sealed partial class FileSaveStore
    {
        public Task<IReadOnlyList<ProfileSummary>> ListProfilesAsync() => Task.Run(ListProfiles);

        private IReadOnlyList<ProfileSummary> ListProfiles()
        {
            var result = new List<ProfileSummary>();
            if (!Directory.Exists(_root))
            { return result; }
            foreach (string directory in Directory.EnumerateDirectories(_root, "profile-*").OrderBy(s => s, StringComparer.Ordinal))
            {
                string id = Path.GetFileName(directory).Substring("profile-".Length);
                try
                { SaveId.Check(id); }
                catch (ArgumentException) { continue; }
                try
                {
                    using var lease = Acquire(directory, false);
                    var current = Current(directory, id);
                    if (current != null)
                    {
                        result.Add(current.Summary(directory));
                    }
                }
                catch (Exception error) when (IsStorageError(error))
                {
                    result.Add(new ProfileSummary(id, Classify(error), Guid.Empty, new Dictionary<string, SaveBlock>()));
                }
            }
            return result;
        }
    }
}
