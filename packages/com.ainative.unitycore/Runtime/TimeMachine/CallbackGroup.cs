#nullable enable
using System;
using System.Collections.Generic;
using UnityEngine.Profiling;

namespace AiNative.UnityCore.TimeMachine
{
    // 四个 Unity 回调阶段采用同一套注册和派发约定。
    internal sealed class CallbackGroup<T>
    {
        private sealed class Entry
        {
            internal readonly int Id;
            internal readonly Action<T> Action;
            internal readonly string Sample;
            internal readonly int Order;

            internal Entry(int id, Action<T> action, string sample, int order)
            {
                Id = id;
                Action = action;
                Sample = sample;
                Order = order;
            }
        }

        private readonly Dictionary<int, Entry> _entries = new Dictionary<int, Entry>();
        private readonly Dictionary<Action<T>, int> _ids = new Dictionary<Action<T>, int>();
        // 一批内保持旧数组，注销按注册编号立即生效。变更只使下一批重新排序。
        private Entry[]? _snapshot;
        private bool _dispatching;

        internal void Register(int id, Action<T> action, string sample, int order)
        {
            Remove(action);
            _entries.Add(id, new Entry(id, action, sample, order));
            _ids.Add(action, id);
            _snapshot = null;
        }

        internal bool Contains(int id)
        {
            return _entries.ContainsKey(id);
        }

        internal void Remove(Action<T> action)
        {
            if (action == null)
            {
                throw new ArgumentNullException(nameof(action));
            }
            if (_ids.TryGetValue(action, out int id))
            {
                Remove(id);
            }
        }

        internal void Remove(int id)
        {
            if (_entries.TryGetValue(id, out Entry entry))
            {
                _entries.Remove(id);
                _ids.Remove(entry.Action);
                _snapshot = null;
            }
        }

        internal void Clear()
        {
            _entries.Clear();
            _ids.Clear();
            _snapshot = null;
        }

        internal void Dispatch(T argument)
        {
            if (_dispatching)
            {
                throw new InvalidOperationException("Cannot reenter a callback phase.");
            }
            if (_entries.Count == 0)
            {
                return;
            }
            if (_snapshot == null)
            {
                _snapshot = new Entry[_entries.Count];
                _entries.Values.CopyTo(_snapshot, 0);
                Array.Sort(_snapshot, (left, right) =>
                {
                    int comparison = right.Order.CompareTo(left.Order);
                    return comparison != 0 ? comparison : left.Id.CompareTo(right.Id);
                });
            }
            Entry[] snapshot = _snapshot;
            _dispatching = true;
            try
            {
                foreach (Entry entry in snapshot)
                {
                    if (!Contains(entry.Id))
                    {
                        continue;
                    }
                    Profiler.BeginSample(entry.Sample);
                    try
                    {
                        entry.Action(argument);
                    }
                    finally
                    {
                        Profiler.EndSample();
                    }
                }
            }
            finally
            {
                _dispatching = false;
            }
        }
    }
}
