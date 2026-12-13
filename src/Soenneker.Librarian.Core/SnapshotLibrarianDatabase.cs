using Soenneker.Atomics.ValueBools;
using Soenneker.Extensions.ValueTask;
using System;
using Soenneker.Utils.Json;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Soenneker.Asyncs.Locks;
using Soenneker.Dtos.IdValuePair;
using Soenneker.Librarian.Abstractions;
using Soenneker.Librarian.Abstractions.Transactions;

namespace Soenneker.Librarian.Core;

/// <summary>Shared single-owner database for providers that atomically replace a complete JSON snapshot.</summary>
/// <remarks>Ordinary mutations remain in memory until Save, UnloadContainer, or disposal. Batches persist before
/// publication. Only one database instance may own a storage address. Stop container operations before disposal.</remarks>
public abstract class SnapshotLibrarianDatabase(ILogger logger) : ILibrarianDatabase
{
    private readonly AsyncLock _gate = new();
    private readonly LibrarianBatchExecutor _batches = new();
    private readonly Dictionary<string, LibrarianContainer> _containers = new(StringComparer.Ordinal);
    private Dictionary<string, List<IdValuePair>>? _snapshot;
    private string? _persistedJson;
    private ValueAtomicBool _disposed = new(false);

    /// <summary>Reads the persisted snapshot; null means the storage address does not exist yet.</summary>
    protected abstract ValueTask<string?> ReadSnapshot(CancellationToken cancellationToken);

    /// <summary>Atomically replaces the persisted snapshot. Failures must throw.</summary>
    protected abstract ValueTask WriteSnapshot(string json, CancellationToken cancellationToken);

    private async ValueTask Load(CancellationToken token)
    {
        if (_snapshot is not null) return;
        string? json = await ReadSnapshot(token).NoSync();
        Dictionary<string, List<IdValuePair>> snapshot = json is null ? new Dictionary<string, List<IdValuePair>>(StringComparer.Ordinal) :
            JsonUtil.Deserialize(json, SnapshotJsonContext.Default.Database) ??
            throw new InvalidDataException("The Librarian snapshot must be a JSON object.");
        foreach ((string name, List<IdValuePair> items) in snapshot)
        {
            if (string.IsNullOrWhiteSpace(name) || items is null)
                throw new InvalidDataException("Invalid container in Librarian snapshot.");
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (IdValuePair item in items)
                if (item is null || item.Id is null || item.Value is null || !ids.Add(item.Id))
                    throw new InvalidDataException("Invalid or duplicate document in Librarian snapshot.");
        }
        _persistedJson = JsonUtil.Serialize(snapshot, SnapshotJsonContext.Default.Database);
        _snapshot = snapshot;
    }

    private LibrarianContainer GetOrCreate(string name, bool allowEmpty = false)
    {
        if (!_containers.TryGetValue(name, out LibrarianContainer? container))
        {
            container = new LibrarianContainer(name, this, logger, _snapshot!.GetValueOrDefault(name), _batches.Gate, allowEmpty)
            {
                SnapshotPending = !_snapshot!.ContainsKey(name)
            };
            _containers.Add(name, container);
        }
        return container;
    }

    public async ValueTask<ILibrarianContainer> GetContainer(string containerName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containerName);
        using (await _gate.Lock(cancellationToken).NoSync())
        {
            ObjectDisposedException.ThrowIf(_disposed.Value, this);
            await Load(cancellationToken).NoSync();
            return GetOrCreate(containerName);
        }
    }

    public async ValueTask<ILibrarianContainer> GetOrCreateContainer(string containerName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containerName);
        using (await _gate.Lock(cancellationToken).NoSync())
        {
            ObjectDisposedException.ThrowIf(_disposed.Value, this);
            await Load(cancellationToken).NoSync();
            return GetOrCreate(containerName, allowEmpty: true);
        }
    }

    public async ValueTask<ILibrarianContainer> GetExistingContainer(string containerName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containerName);
        using (await _gate.Lock(cancellationToken).NoSync())
        {
            ObjectDisposedException.ThrowIf(_disposed.Value, this);
            await Load(cancellationToken).NoSync();
            if (!_containers.ContainsKey(containerName) && !_snapshot!.ContainsKey(containerName))
                throw new KeyNotFoundException($"Container '{containerName}' does not exist.");
            return GetOrCreate(containerName, allowEmpty: true);
        }
    }

    public ValueTask MarkDirty(string containerName, CancellationToken cancellationToken = default)
    {
        // Save captures every loaded container under the mutation gate, including mutations whose notification is delayed.
        ObjectDisposedException.ThrowIf(_disposed.Value, this);
        return ValueTask.CompletedTask;
    }

    public async ValueTask Save(CancellationToken cancellationToken = default)
    {
        using (await _gate.Lock(cancellationToken).NoSync())
        {
            ObjectDisposedException.ThrowIf(_disposed.Value, this);
            await SavePending(cancellationToken).NoSync();
        }
    }

    private async ValueTask SavePending(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_snapshot is null) return;
        using (await _batches.Gate.Lock(token).NoSync())
        {
            Dictionary<string, List<IdValuePair>>? snapshots = null;
            foreach ((string name, LibrarianContainer container) in _containers)
                if (container.SnapshotPending)
                    (snapshots ??= new(StringComparer.Ordinal)).Add(name, container.SnapshotForBatch());
            if (snapshots is not null) await Persist(snapshots, token).NoSync();
        }
    }

    private async ValueTask Persist(IReadOnlyDictionary<string, List<IdValuePair>> snapshots, CancellationToken token)
    {
        var next = new Dictionary<string, List<IdValuePair>>(_snapshot!, StringComparer.Ordinal);
        foreach ((string name, List<IdValuePair> items) in snapshots) next[name] = items;
        string json = JsonUtil.Serialize(next, SnapshotJsonContext.Default.Database);
        if (!string.Equals(json, _persistedJson, StringComparison.Ordinal))
        {
            await WriteSnapshot(json, token).NoSync();
            _snapshot = next;
            _persistedJson = json;
        }
        // Still under the mutation gate. Failed writes leave all pending flags intact.
        foreach (string name in snapshots.Keys) _containers[name].SnapshotPending = false;
    }

    public async ValueTask<bool> Execute(LibrarianBatch batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        batch.ValidateConcurrency(supportsVersions: false);
        using (await _gate.Lock(cancellationToken).NoSync())
        {
            ObjectDisposedException.ThrowIf(_disposed.Value, this);
            await Load(cancellationToken).NoSync();
            for (int i = 0; i < batch.Writes.Count; i++) GetOrCreate(batch.Writes[i].Container);
            for (int i = 0; i < batch.Conditions.Count; i++) GetOrCreate(batch.Conditions[i].Container);
            return await _batches.ExecuteCore(batch, _containers, Persist, cancellationToken, pendingOnly: true).NoSync();
        }
    }

    public async ValueTask<bool> UnloadContainer(string containerName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containerName);
        using (await _gate.Lock(cancellationToken).NoSync())
        {
            ObjectDisposedException.ThrowIf(_disposed.Value, this);
            if (!_containers.ContainsKey(containerName)) return false;
            await SavePending(cancellationToken).NoSync();
            _containers.Remove(containerName, out LibrarianContainer? container);
            container!.Dispose();
            return true;
        }
    }

    public virtual async ValueTask DisposeAsync()
    {
        using (await _gate.Lock(CancellationToken.None).NoSync())
        {
            if (_disposed.Value) return;
            // Keep state available for retry if flushing fails.
            await SavePending(CancellationToken.None).NoSync();
            _disposed.TrySetTrue();
            foreach (LibrarianContainer container in _containers.Values) container.Dispose();
            _containers.Clear();
            _snapshot = null;
            _persistedJson = null;
        }
    }

    /// <summary>Disposes this owner without saving pending writes, for explicit recovery from an external storage conflict.</summary>
    /// <remarks>Stop container operations first. This permanently invalidates the owner and its containers.</remarks>
    protected async ValueTask DisposeWithoutSaving()
    {
        using (await _gate.Lock(CancellationToken.None).NoSync())
        {
            if (!_disposed.TrySetTrue()) return;
            foreach (LibrarianContainer container in _containers.Values) container.Dispose();
            _containers.Clear();
            _snapshot = null;
            _persistedJson = null;
        }
    }
}
