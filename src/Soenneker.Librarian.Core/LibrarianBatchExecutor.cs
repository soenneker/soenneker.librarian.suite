using System;
using System.Buffers;
using System.Collections.Generic;
using Soenneker.Librarian.Core.Indexes;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Asyncs.Locks;
using Soenneker.Dtos.IdValuePair;
using Soenneker.Extensions.ValueTask;
using Soenneker.Librarian.Abstractions.Transactions;

namespace Soenneker.Librarian.Core;

/// <summary>Coordinates in-memory container operations with prepared atomic batches.</summary>
public sealed class LibrarianBatchExecutor
{
    /// <summary>The gate supplied to every container owned by the database.</summary>
    public AsyncLock Gate { get; } = new();

    // Only the gate owner can stage changes. Never retain documents or oversized batches.
    private Dictionary<string, Dictionary<string, LibrarianPreparedWrite>> _prepared = new(StringComparer.Ordinal);
    private ArrayBufferWriter<IndexKey?> _keys = new();
    private readonly Stack<Dictionary<string, LibrarianPreparedWrite>> _spares = new();

    /// <summary>Validates and stages all changes, optionally persists their snapshots, then publishes them together.</summary>
    /// <remarks>The provider must prevent container creation, unloading and disposal during this call.
    /// The persistence callback must not call container operations because the shared gate is held.</remarks>
    public ValueTask<bool> Execute(LibrarianBatch batch, IReadOnlyDictionary<string, LibrarianContainer> containers,
        Func<IReadOnlyDictionary<string, List<IdValuePair>>, CancellationToken, ValueTask>? persist = null, CancellationToken cancellationToken = default)
        => ExecuteCore(batch, containers, persist, cancellationToken, pendingOnly: false);

    internal async ValueTask<bool> ExecuteCore(LibrarianBatch batch, IReadOnlyDictionary<string, LibrarianContainer> containers,
        Func<IReadOnlyDictionary<string, List<IdValuePair>>, CancellationToken, ValueTask>? persist, CancellationToken cancellationToken, bool pendingOnly)
    {
        ArgumentNullException.ThrowIfNull(batch);
        batch.ValidateConcurrency(supportsVersions: false);
        using (await Gate.Lock(cancellationToken).NoSync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int i = 0; i < batch.Conditions.Count; i++)
            {
                LibrarianCondition condition = batch.Conditions[i];
                if (!string.Equals(containers[condition.Container].ReadForBatch(condition.Id), condition.ExpectedValue, StringComparison.Ordinal)) return false;
            }
            if (batch.Writes.Count == 0) return true;
            try
            {
                bool changed = false;
                for (int i = 0; i < batch.Writes.Count; i++)
                {
                    LibrarianWrite write = batch.Writes[i];
                    if (!_prepared.TryGetValue(write.Container, out Dictionary<string, LibrarianPreparedWrite>? state))
                    {
                        state = _spares.Count == 0 ? new(StringComparer.OrdinalIgnoreCase) : _spares.Pop();
                        _prepared.Add(write.Container, state);
                    }
                    containers[write.Container].PrepareBatchWrite(write, state, _keys, cancellationToken);
                    changed |= state.Count != 0;
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (persist is not null && changed)
                {
                    var snapshots = new Dictionary<string, List<IdValuePair>>(StringComparer.Ordinal);
                    foreach ((string name, LibrarianContainer container) in containers)
                    {
                        var state = _prepared.GetValueOrDefault(name);
                        if (pendingOnly && !container.SnapshotPending && state is not { Count: > 0 }) continue;
                        snapshots.Add(name, container.SnapshotForBatch(state));
                    }
                    await persist(snapshots, cancellationToken).NoSync();
                    // Persistence is the commit point. Do not cancel publication after it succeeds.
                }
                foreach (var pair in _prepared) containers[pair.Key].PublishBatch(pair.Value, _keys.WrittenSpan);
                return true;
            }
            finally
            {
                foreach (var pair in _prepared)
                {
                    if (_spares.Count >= 16 || pair.Value.Capacity > 512) continue;
                    pair.Value.Clear();
                    _spares.Push(pair.Value);
                }
                if (_keys.Capacity > 1024) _keys = new();
                else _keys.Clear();
                if (_prepared.Capacity > 128) _prepared = new(StringComparer.Ordinal);
                else _prepared.Clear();
            }
        }
    }
}
