using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEngine;

namespace AiNative.Unity.Localization.Editor
{
    [Serializable]
    public sealed class Candidate
    {
        public string id, task, version, language, @base, text, source, location, origin, reason;
        public string memory, review, status, current, conflict, action;
        public bool locked, stale;
        public Quality quality;
        [NonSerialized] public bool Selected;
    }

    [Serializable]
    public sealed class Quality
    {
        public string[] errors, warnings;
    }

    [Serializable]
    public sealed class TranslationRequest
    {
        public string op, game, revision, mode, label, language, profile;
        public Candidate[] items;
        public string[] tasks;
        public int maxCalls, budget, steps = 1;
        public bool confirm, authorizeExternal, allowUnpriced;
    }

    [Serializable]
    public sealed class TranslationResult
    {
        public string game, revision, status, url, model, catalog, error;
        public bool ok, external, known;
        public long estimated, spent;
        public int calls, planned;
        public Candidate[] items, changes, conflicts, invalid;
        public string[] scope;
    }

    public static class TranslationTools
    {
        public static Candidate[] KeepDrafts(Candidate[] previous, Candidate[] current, Candidate[] accepted)
        {
            var saved = accepted.Select(t => t.task).ToHashSet();
            var rows = current.ToDictionary(t => t.task);
            foreach (var old in previous)
            {
                if (saved.Contains(old.task) || old.text == old.@base && string.IsNullOrEmpty(old.reason)) { continue; }
                if (rows.TryGetValue(old.task, out var fresh))
                {
                    old.locked = fresh.locked;
                    old.stale = fresh.stale || old.version != fresh.version || old.@base != fresh.@base;
                    old.location = fresh.location;
                }
                else { old.stale = true; }
                rows[old.task] = old;
            }
            return rows.Values.ToArray();
        }

        public static async Task<TranslationResult> Send(string root, TranslationRequest request, bool queue = false)
        {
            string args = "--root " + LocalizationTools.Quote(root);
            string script = queue ? "localization_queue.py" : "localization_agent.py";
            if (queue)
            {
                string folder = Path.Combine(LocalizationTools.Project, "Library/AiNativeLocalization/Model");
                args += " --cache " + LocalizationTools.Quote(folder);
            }
            string json = await LocalizationTools.Run(LocalizationTools.Repository, script, args, JsonUtility.ToJson(request));
            var reply = JsonUtility.FromJson<TranslationResult>(json);
            if (!reply.ok) { throw new InvalidOperationException(reply.error); }
            if (request.op == "query")
            {
                foreach (var item in reply.items)
                {
                    item.action = "approve";
                    item.status = "ready";
                    item.text = item.@base;
                    item.origin = "Human";
                }
            }
            return reply;
        }
    }
}
