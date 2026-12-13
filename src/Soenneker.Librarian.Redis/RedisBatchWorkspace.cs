using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Soenneker.Librarian.Abstractions.Transactions;

namespace Soenneker.Librarian.Redis;

// Each admitted batch exclusively owns a workspace through all retries. The database
// admission limit bounds the number retained, even when several operations overlap.
internal sealed class RedisBatchWorkspace(ConcurrentQueue<RedisBatchWorkspace> pool, bool compact) : IDisposable
{
    private readonly Dictionary<string, RedisBatchGroup> _groups = new(StringComparer.Ordinal);
    private readonly List<RedisBatchGroup> _ordered = [];
    internal RedisBatchCommands Commands = new(compact);
    internal int Count => _groups.Count;
    internal RedisBatchGroup this[int index] => _ordered[index];
    internal RedisBatchGroup this[string name] => _groups[name];
    internal bool Contains(string name) => _groups.ContainsKey(name);

    internal void Collect(LibrarianBatch batch)
    {
        for (int i = 0; i < batch.Writes.Count; i++)
        {
            LibrarianWrite write = batch.Writes[i];
            Get(write.Container).Writes.Add(write);
        }
        for (int i = 0; i < batch.Conditions.Count; i++)
        {
            LibrarianCondition condition = batch.Conditions[i];
            Get(condition.Container).Conditions.Add(condition);
        }
    }

    private RedisBatchGroup Get(string name)
    {
        if (_groups.TryGetValue(name, out var group)) return group;
        int index = Count;
        if (index == _ordered.Count) _ordered.Add(new RedisBatchGroup());
        group = _ordered[index];
        group.Name = name;
        _groups.Add(name, group);
        return group;
    }

    public void Dispose()
    {
        // Discard oversized workspaces. Never pool document data or container references.
        if (Count > 32 || !Commands.Reset()) return;
        for (int i = 0; i < Count; i++)
        {
            RedisBatchGroup group = _ordered[i];
            if (group.Writes.Capacity > 128 || group.Conditions.Capacity > 128) return;
            group.Writes.Clear();
            group.Conditions.Clear();
            group.Name = null!;
            group.Container = null!;
        }
        _groups.Clear();
        pool.Enqueue(this);
    }
}
