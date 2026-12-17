using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AiNative.Save
{
    public sealed class SaveRequest
    {
        internal readonly TaskCompletionSource<SaveResult> Source =
            new TaskCompletionSource<SaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        public Guid Id { get; }
        public Task<SaveResult> Completion => Source.Task;
        public bool Accepted { get; internal set; }

        internal SaveRequest(Guid id) => Id = id;
    }

    public sealed partial class ProfileSession
    {
        private sealed class Pending
        {
            internal readonly SaveChange Change;
            internal readonly ProfileImage Image;
            internal readonly CancellationToken Token;
            internal readonly Durability Durability;
            internal readonly bool Auto;
            internal readonly SaveRequest Request;
            internal long Sequence;

            internal Pending(SaveChange change, ProfileImage image, bool auto, CancellationToken token, Durability durability)
            {
                Change = change;
                Image = image;
                Auto = auto;
                Token = token;
                Durability = durability;
                Request = new SaveRequest(image.CommitId);
            }
        }

        private readonly List<Pending> _queue = new List<Pending>();
        private volatile Pending? _unknown;
        private long _sequence;
        private int _failuresThroughUnknown;
        private Task _drain = Task.CompletedTask;
        private bool _draining;
        private volatile bool _closing;
        // Retain intent and versions only. Keeping failed images would pin the entire profile.
        private sealed class FailedWrite
        {
            internal bool PositionOnly => Keys.Count == 1 && Keys.ContainsKey("@continue");
            internal readonly string Target;
            private readonly Durability _durability;
            internal readonly long Sequence;
            internal readonly SaveStatus Status;
            internal readonly Dictionary<string, long> Keys;

            internal FailedWrite(Pending request, SaveStatus status)
            {
                Target = request.Change.Target;
                _durability = request.Durability;
                Sequence = request.Sequence;
                Status = status;
                Keys = request.Change.PendingKeys();
            }

            private bool CanSupersede(Pending request) => Sequence < request.Sequence && _durability <= request.Durability;

            internal bool ReplacedByFailure(Pending request, Dictionary<string, long> keys) =>
                CanSupersede(request) && (PositionOnly || Target == request.Change.Target) &&
                Keys.All(pair => keys.TryGetValue(pair.Key, out long version) && version >= pair.Value);

            internal bool Confirm(Pending request, Dictionary<string, long> keys)
            {
                if (!CanSupersede(request))
                { return false; }
                // One profile has one continue pointer. A later selection supersedes the old destination.
                if (keys.ContainsKey("@continue"))
                { Keys.Remove("@continue"); }
                if (Keys.Count == 0)
                { return true; }
                // All non-position data must still be covered together by a single write to this target.
                if (Target != request.Change.Target || Keys.Any(pair => pair.Key != "@continue" &&
                    !(request.Change.HasSummary && pair.Key == Target + "@summary") &&
                    (!keys.TryGetValue(pair.Key, out long version) || version < pair.Value)))
                { return false; }
                if (!Keys.ContainsKey("@continue"))
                { return true; }
                Keys.Clear();
                Keys.Add("@continue", 0);
                return false;
            }
        }

        private readonly List<FailedWrite> _failed = new List<FailedWrite>();
        private const int Capacity = 16;
        public int ConsecutiveFailures { get; private set; }
        public DateTimeOffset? LastSavedUtc { get; private set; }
        public SaveStatus? LastStatus { get; private set; }
        public Guid? UnresolvedCommit => _unknown?.Image.CommitId;
        public int QueueDepth { get { lock (_queue) { return _queue.Count; } } }
        public IReadOnlyList<string> DirtyKeys
        {
            get
            {
                lock (_versions)
                {
                    return _versions.Where(p => !_saved.TryGetValue(p.Key, out long v) || v != p.Value)
                        .Select(p => p.Key).Union(_failed.SelectMany(f => f.Keys.Keys)).ToArray();
                }
            }
        }

        /// <summary>Only the owner may explicitly abandon an unsuccessful point write.</summary>
        public bool DiscardFailed(SavePoint point)
        {
            lock (_queue)
            {
                if (_draining || _unknown != null || IsClosed)
                { return false; }
                lock (_versions)
                {
                    foreach (var failure in _failed.Where(f => f.Target == point.Prefix))
                    {
                        foreach (var key in failure.Keys)
                        {
                            if (key.Value > 0 && Version(key.Key) == key.Value)
                            {
                                _saved[key.Key] = key.Value;
                            }
                        }
                    }
                    _failed.RemoveAll(f => f.Target == point.Prefix);
                    if (LastStatus != SaveStatus.Success)
                    {
                        LastStatus = LatestFailure()?.Status;
                        if (LastStatus == null)
                        { ConsecutiveFailures = 0; }
                    }
                }
                return true;
            }
        }

        /// <summary>After explicit consent, abandon only the pointer update and adopt the latest disk baseline.</summary>
        public async Task<SaveStatus> SkipPositionAsync(SavePoint point)
        {
            if (_unknown != null)
            { return SaveStatus.OutcomeUnknown; }
            if (point == null)
            { return SaveStatus.Invalid; }
            long sequence;
            lock (_queue)
            { sequence = _sequence; }
            ProfileImage baseline = Image;
            var read = await Task.Run(() => _store.Read(baseline.ProfileId)).ConfigureAwait(false);
            if (!read.Succeeded || read.Image == null)
            { return read.Status; }
            if (!Registry.ValidSubmission(read.Image))
            { return SaveStatus.Incompatible; }
            lock (_queue)
            {
                if (_unknown != null)
                { return SaveStatus.OutcomeUnknown; }
                if (IsClosed || _draining || baseline != Image || sequence != _sequence)
                { return SaveStatus.Busy; }
                lock (_versions)
                {
                    // The newly loaded point may have conflicted before its request could be queued.
                    // Explicitly skipping the profile pointer also supersedes its previous destination.
                    if (_failed.Any(f => !f.PositionOnly) ||
                        _versions.Any(v => !_saved.TryGetValue(v.Key, out long n) || v.Value != n))
                    { return SaveStatus.Busy; }
                    _failed.Clear();
                    LastStatus = null;
                    ConsecutiveFailures = 0;
                    _image = read.Image;
                    return SaveStatus.Success;
                }
            }
        }

        private bool Reserve(SaveChange change, out ProfileImage? candidate)
        {
            candidate = null;
            if (change.Owner != this || change.Sealed)
            {
                return false;
            }
            candidate = change.Seal();
            return true;
        }

        public SaveRequest RequestAutoSave(SaveChange change, CancellationToken cancellation = default)
        {
            if (!Reserve(change, out ProfileImage? candidate) || candidate == null)
            {
                var invalid = new SaveRequest(Guid.Empty);
                invalid.Source.SetResult(new SaveResult(SaveStatus.Invalid));
                return invalid;
            }
            return Enqueue(change, candidate, true, cancellation, Durability.Normal);
        }

        private SaveRequest Enqueue(SaveChange change, ProfileImage candidate, bool auto,
            CancellationToken token, Durability durability)
        {
            var pending = new Pending(change, candidate, auto, token, durability);
            lock (_queue)
            {
                SaveStatus status = _closed || _closing ? SaveStatus.Closed : change.Status;
                if (_unknown != null && status == SaveStatus.Success)
                {
                    status = SaveStatus.Busy;
                }
                if (status == SaveStatus.Success && token.IsCancellationRequested)
                {
                    status = SaveStatus.Cancelled;
                }
                if (status == SaveStatus.Success && _queue.Count > 0 && CanMerge(_queue[_queue.Count - 1], pending))
                {
                    Pending old = _queue[_queue.Count - 1];
                    _queue.RemoveAt(_queue.Count - 1);
                    old.Request.Source.SetResult(new SaveResult(SaveStatus.Merged, pending.Request.Id));
                }
                if (status == SaveStatus.Success && _queue.Count >= Capacity)
                {
                    status = SaveStatus.Busy;
                }
                if (status != SaveStatus.Success)
                {
                    pending.Request.Source.SetResult(new SaveResult(status, candidate.CommitId));
                    return pending.Request;
                }
                pending.Sequence = checked(++_sequence);
                pending.Request.Accepted = true;
                _queue.Add(pending);
                if (!_draining)
                {
                    _draining = true;
                    _drain = Task.Run(DrainAsync);
                }
                return pending.Request;
            }
        }

        private static bool CanMerge(Pending older, Pending newer)
        {
            SaveChange a = older.Change;
            SaveChange b = newer.Change;
            return older.Auto && newer.Auto && a.Mergeable && b.Mergeable && a.Baseline == b.Baseline &&
                a.Point.Prefix == b.Point.Prefix && (!a.HasSummary || b.HasSummary) && a.Captured.All(p =>
                    b.Captured.TryGetValue(p.Key, out long version) && version >= p.Value);
        }

        private async Task DrainAsync()
        {
            while (true)
            {
                Pending next;
                lock (_queue)
                {
                    if (_queue.Count == 0)
                    {
                        _draining = false;
                        return;
                    }
                    next = _queue[0];
                    _queue.RemoveAt(0);
                }
                await _writer.WaitAsync().ConfigureAwait(false);
                try
                {
                    SaveResult result = Publish(next);
                    if (!result.Succeeded && result.Status != SaveStatus.OutcomeUnknown)
                    {
                        RememberFailure(next, result.Status);
                    }
                    LastStatus = result.Status;
                    if (!result.Succeeded && result.Status != SaveStatus.Cancelled)
                    {
                        ConsecutiveFailures++;
                    }
                    if (result.Status == SaveStatus.OutcomeUnknown)
                    {
                        _failuresThroughUnknown = ConsecutiveFailures;
                    }
                    next.Request.Source.SetResult(result);
                }
                catch (Exception error)
                {
                    // A throwing store may already have published this commit.
                    lock (_queue)
                    { _unknown = next; }
                    LastStatus = SaveStatus.OutcomeUnknown;
                    _failuresThroughUnknown = ++ConsecutiveFailures;
                    next.Request.Source.SetException(error);
                }
                finally
                {
                    _writer.Release();
                }
            }
        }

        private FailedWrite? LatestFailure() => _failed.OrderByDescending(f => f.Sequence).FirstOrDefault();

        private void RememberFailure(Pending pending, SaveStatus status)
        {
            lock (_versions)
            {
                var failure = new FailedWrite(pending, status);
                _failed.RemoveAll(f => f.ReplacedByFailure(pending, failure.Keys));
                _failed.Add(failure);
                LastStatus = LatestFailure()!.Status;
            }
        }

        private SaveResult Publish(Pending next)
        {
            if (_unknown != null)
            {
                return new SaveResult(SaveStatus.Busy, next.Image.CommitId);
            }
            if (next.Token.IsCancellationRequested)
            {
                return new SaveResult(SaveStatus.Cancelled, next.Image.CommitId);
            }
            if (next.Change.Baseline != _image)
            {
                return new SaveResult(SaveStatus.Conflict, next.Image.CommitId);
            }
            SaveResult result = _store.Publish(next.Image, next.Durability, next.Token);
            if (result.Succeeded)
            {
                Confirm(next);
            }
            else if (result.Status == SaveStatus.OutcomeUnknown)
            {
                lock (_queue)
                { _unknown = next; }
            }
            return result;
        }

        private void Confirm(Pending next)
        {
            lock (_versions)
            {
                foreach (var capture in next.Change.Captured)
                {
                    _saved[capture.Key] = capture.Value;
                }
                if (_failed.Count != 0)
                {
                    var keys = next.Change.PendingKeys();
                    _failed.RemoveAll(f => f.Confirm(next, keys));
                }
                _image = next.Image;
                LastSavedUtc = DateTimeOffset.UtcNow;
                var latest = LatestFailure();
                LastStatus = latest != null && latest.Sequence > next.Sequence ? latest.Status : SaveStatus.Success;
                ConsecutiveFailures = next == _unknown ? ConsecutiveFailures - _failuresThroughUnknown : 0;
            }
        }

        public async Task<SaveResult> ResolveCommitAsync(Guid id, CancellationToken cancellation = default)
        {
            await _writer.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                Pending? pending = _unknown;
                if (pending != null && pending.Image.CommitId != id)
                {
                    return new SaveResult(SaveStatus.OutcomeUnknown, id);
                }
                SaveResult read = await Task.Run(() => ResolveStored(id, pending), cancellation).ConfigureAwait(false);
                if (read.CommitId != id)
                {
                    return new SaveResult(SaveStatus.OutcomeUnknown, id);
                }
                if (pending == null || (read.Status != SaveStatus.NotFound && !read.Succeeded))
                {
                    return read;
                }
                if (read.Succeeded)
                {
                    Confirm(pending);
                }
                else
                {
                    RememberFailure(pending, SaveStatus.NotFound);
                }
                lock (_queue)
                {
                    _unknown = null;
                }
                return read;
            }
            finally
            {
                _writer.Release();
            }
        }

        private SaveResult ResolveStored(Guid id, Pending? pending)
        {
            if (_store is ICommitResolutionStore receipts)
            {
                return receipts.ResolveCommit(_image.ProfileId, id);
            }
            SaveResult latest = _store.Read(_image.ProfileId);
            if (latest.Succeeded && latest.CommitId == id)
            {
                return latest;
            }
            if (latest.Succeeded && pending != null && latest.CommitId == pending.Image.ParentId)
            {
                return new SaveResult(SaveStatus.NotFound, id);
            }
            return new SaveResult(SaveStatus.OutcomeUnknown, id);
        }

        public async Task<SaveStatus> FlushAsync()
        {
            Task drain;
            lock (_queue)
            { drain = _drain; }
            await drain.ConfigureAwait(false);
            if (_unknown != null)
            {
                return SaveStatus.OutcomeUnknown;
            }
            if (LastStatus.HasValue && LastStatus != SaveStatus.Success)
            {
                return LastStatus.Value;
            }
            lock (_versions)
            {
                if (_failed.Count != 0)
                {
                    return LatestFailure()!.Status;
                }
                return DirtyKeys.Count > 0 ? SaveStatus.Busy : SaveStatus.Success;
            }
        }

        public async Task<SaveStatus> CloseAsync(bool discardUnsaved = false, Action? beforeClose = null,
            Func<Task<bool>>? validateReplacement = null)
        {
            lock (_queue)
            {
                if (_closing || _closed)
                {
                    return _closed ? SaveStatus.Closed : SaveStatus.Busy;
                }
                _closing = true;
            }
            try
            {
                // The host installs an already prepared replacement on its own context.
                // A failed installation must leave this session open for another attempt.
                SaveStatus status = await FlushAsync();
                if (status == SaveStatus.Success || (discardUnsaved && status != SaveStatus.OutcomeUnknown))
                {
                    if (validateReplacement != null && !await validateReplacement())
                    {
                        return SaveStatus.Conflict;
                    }
                    beforeClose?.Invoke();
                    _closed = true;
                }
                return status;
            }
            finally
            {
                lock (_queue)
                { _closing = false; }
            }
        }
    }
}
