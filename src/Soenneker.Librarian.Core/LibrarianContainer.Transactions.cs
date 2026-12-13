using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using Soenneker.Dtos.IdValuePair;
using Soenneker.Librarian.Abstractions.Transactions;
using Soenneker.Librarian.Core.Indexes;

namespace Soenneker.Librarian.Core;

public sealed partial class LibrarianContainer
{
    internal string? ReadForBatch(string id)
    {
        ThrowIfDisposed();
        return _items.GetValueOrDefault(id);
    }

    internal List<IdValuePair> SnapshotForBatch(Dictionary<string, LibrarianPreparedWrite>? state = null)
    {
        ThrowIfDisposed();
        var result = new List<IdValuePair>(_items.Count);
        foreach (KeyValuePair<string, string> pair in _items)
        {
            string? value = state is not null && state.TryGetValue(pair.Key, out LibrarianPreparedWrite write) ? write.Value : pair.Value;
            if (value is not null) result.Add(new IdValuePair { Id = pair.Key, Value = value });
        }
        if (state is not null)
            foreach ((string id, LibrarianPreparedWrite write) in state)
                if (write.Value is not null && !_items.ContainsKey(id)) result.Add(new IdValuePair { Id = id, Value = write.Value });
        return result;
    }

    internal void PrepareBatchWrite(LibrarianWrite write, Dictionary<string, LibrarianPreparedWrite> state,
        ArrayBufferWriter<IndexKey?> buffer, CancellationToken token)
    {
        ThrowIfDisposed();
        token.ThrowIfCancellationRequested();
        bool exists = _items.TryGetValue(write.Id, out string? current);
        if (write.Value is null && !exists) return;
        if (string.Equals(current, write.Value, StringComparison.Ordinal))
        {
            // Stage the version change until the batch commits, without rebuilding indexes.
            state.Add(write.Id, new LibrarianPreparedWrite(write.Value, 0, Unchanged: true));
            return;
        }
        int offset = buffer.WrittenCount;
        int count = _indexes.Count + _automaticIndexes.Count;
        if (write.Value is not null && count != 0)
        {
            Span<IndexKey?> keys = buffer.GetSpan(count);
            var i = 0;
            try
            {
                if (_indexes.Count > 0)
                {
                    using JsonDocument document = JsonDocument.Parse(write.Value);
                    foreach (DocumentIndex index in _indexes.Values) keys[i++] = index.Extract(document.RootElement);
                }
                foreach (AutomaticIndexGroup group in _automaticIndexGroups.Values)
                {
                    object? value = group.Deserialize(write.Value);
                    foreach (AutomaticIndex index in group.Indexes) keys[i++] = index.Extract(value);
                }
            }
            finally
            {
                // Include partially extracted keys in cleanup on validation failure.
                buffer.Advance(i);
            }
        }
        state.Add(write.Id, new LibrarianPreparedWrite(write.Value, offset));
    }

    internal void PublishBatch(Dictionary<string, LibrarianPreparedWrite> state, ReadOnlySpan<IndexKey?> keys)
    {
        bool changed = false;
        foreach ((string id, LibrarianPreparedWrite write) in state)
        {
            if (write.Value is null)
            {
                changed = true;
                _items.Remove(id);
                _versions.Remove(id);
                foreach (DocumentIndex index in _indexes.Values) index.Remove(id);
                foreach (AutomaticIndex index in _automaticIndexes.Values) index.Index.Remove(id);
            }
            else
            {
                _versions.Remove(id);
                if (write.Unchanged) continue;
                changed = true;
                _items[id] = write.Value;
                ApplyIndexKeys(id, keys[write.KeyOffset..]);
                int i = write.KeyOffset + _indexes.Count;
                foreach (AutomaticIndexGroup group in _automaticIndexGroups.Values)
                    foreach (AutomaticIndex index in group.Indexes) index.Index.Set(id, keys[i++]);
            }
        }
        if (changed) _queryScanSnapshot = null;
    }
}
