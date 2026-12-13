using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Librarian.Abstractions.Transactions;
using StackExchange.Redis;

namespace Soenneker.Librarian.Redis;

public sealed partial class RedisLibrarianDatabase
{
    private readonly ConcurrentQueue<RedisBatchWorkspace> _workspaces = new();
    private static readonly Meter Meter = new("Soenneker.Librarian.Redis");
    private static readonly Counter<long> BatchConflicts = Meter.CreateCounter<long>("librarian.redis.batch.conflicts");

    private static readonly Histogram<double> BatchWait = Meter.CreateHistogram<double>("librarian.redis.batch.wait", "ms");

    internal static void RecordConditionConflict(LibrarianCondition condition)
    {
        if (BatchConflicts.Enabled)
            BatchConflicts.Add(1, new KeyValuePair<string, object?>("container", condition.Container),
                new KeyValuePair<string, object?>("condition", condition.ExpectedValue is null ? "missing" : "value"));
    }

    private const string CheckConditionsScript = """
        for i = 1, #KEYS do
            local value = redis.call('HGET', KEYS[i], 'json')
            if ARGV[i * 2 - 1] == '0' then
                if value ~= false then return -i end
            elseif value ~= ARGV[i * 2] then
                return -i
            end
        end
        return 1
        """;

    public ValueTask<bool> Execute(LibrarianBatch batch, CancellationToken cancellationToken = default) =>
        Execute(batch, null, [], cancellationToken);

    /// <summary>Creates a batch executor that treats addresses in the named collection as case-insensitive
    /// fields of a single Redis hash. These fields live separately from regular Librarian documents.
    /// Field conditions and writes commit atomically with the batch's regular document operations.</summary>
    public Func<LibrarianBatch, CancellationToken, ValueTask<bool>> CreateHashBatchExecutor(string collection)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        return (batch, token) => Execute(batch, collection, [], token);
    }

    /// <summary>Applies counter increments and hash-field writes atomically with the guarded document batch.
    /// Each counter has one absolute expiry shared by its slots. Use the same expiry for every increment of a named counter.</summary>
    public ValueTask<bool> ExecuteCounterBatch(LibrarianBatch batch, string hashCollection, ReadOnlySpan<RedisCounterIncrement> increments,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hashCollection);
        foreach (var increment in increments)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(increment.Name);
            ArgumentOutOfRangeException.ThrowIfNegative(increment.Slot);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(increment.Slot, 65535);
            ArgumentOutOfRangeException.ThrowIfLessThan(increment.Amount, 1);
            ArgumentOutOfRangeException.ThrowIfLessThan(increment.ExpiresAtUnixMilliseconds, 1);
        }
        return Execute(batch, hashCollection, increments.ToArray(), cancellationToken);
    }

    /// <summary>Returns the Redis string key used by a named batch counter.</summary>
    public RedisKey GetCounterKey(string name) => StoragePrefix + ":counters:" + RedisIndexValue.KeySegment(name);

    private async ValueTask<bool> Execute(LibrarianBatch batch, string? hashCollection, RedisCounterIncrement[] increments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        batch.ValidateConcurrency(supportsVersions: false);
        long started = BatchWait.Enabled ? Stopwatch.GetTimestamp() : 0;
        using var slot = await _batchSlots.Acquire(cancellationToken).NoSync();
        if (started != 0) BatchWait.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        using RedisBatchWorkspace groups = _workspaces.TryDequeue(out var spare) ? spare : new(_workspaces, UseCompactStorage);
        groups.Collect(batch);
        using (await _gate.Lock(cancellationToken).NoSync())
        {
            ObjectDisposedException.ThrowIf(_disposed.Value, this);
            if (groups.Count == 0 && increments.Length == 0) return true;
            for (int i = 0; i < groups.Count; i++)
            {
                RedisBatchGroup group = groups[i];
                string name = group.Name;
                if (!_containers.TryGetValue(name, out var container))
                    _containers.Add(name, container = new RedisLibrarianContainer(name, this));
                group.Container = (RedisLibrarianContainer)container;
            }
            lock (_batchLifetime) _activeBatches++;
        }
        try
        {
            IDatabase store = await GetStore(cancellationToken).NoSync();
            bool usesHash = hashCollection is not null && groups.Contains(hashCollection);
            if (batch.Writes.Count == 0 && !usesHash && increments.Length == 0)
            {
                var keys = new RedisKey[batch.Conditions.Count];
                var values = new RedisValue[keys.Length * 2];
                for (var i = 0; i < keys.Length; i++)
                {
                    LibrarianCondition condition = batch.Conditions[i];
                    keys[i] = groups[condition.Container].Container.BatchDocument(condition.Id);
                    values[i * 2] = condition.ExpectedValue is null ? "0" : "1";
                    values[i * 2 + 1] = condition.ExpectedValue ?? "";
                }
                cancellationToken.ThrowIfCancellationRequested();
                long result = (long)await store.ScriptEvaluateAsync(CheckConditionsScript, keys, values).WaitAsync(cancellationToken).NoSync();
                if (result < 0) RecordConditionConflict(batch.Conditions[checked((int)-result - 1)]);
                return result == 1;
            }
            for (var attempt = 0; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (attempt != 0 && !groups.Commands.Reset()) groups.Commands = new RedisBatchCommands(UseCompactStorage);
                RedisBatchCommands commands = groups.Commands;
                const int pipelineSize = 8;
                for (int offset = 0; offset < groups.Count; offset += pipelineSize)
                {
                    int count = Math.Min(pipelineSize, groups.Count - offset);
                    List<RedisKey>? keys = null;
                    List<RedisValue>? args = null;
                    int requested = 0;
                    for (int i = 0; i < count; i++)
                    {
                        RedisBatchGroup group = groups[offset + i];
                        group.SnapshotPosition = 0;
                        if (group.Name == hashCollection) continue;
                        var container = group.Container;
                        if (attempt == 0 && container.TryPrepareIndexedRow(group.Conditions, group.Writes, commands))
                        {
                            group.SnapshotPosition = -1;
                            continue;
                        }
                        if (!container.NeedsBatchSnapshot(group.Writes.Count, attempt == 0)) continue;
                        group.SnapshotPosition = ++requested;
                        container.AppendBatchRead(keys ??= [], args ??= [], group.Conditions, group.Writes);
                    }
                    RedisResult[] snapshots = keys is null ? [] : (RedisResult[])(await store.ScriptEvaluateAsync(
                        RedisLibrarianContainer.PrepareBatchScript, keys.ToArray(), args!.ToArray()).WaitAsync(cancellationToken).NoSync())!;
                    for (int i = 0; i < count; i++)
                    {
                        RedisBatchGroup group = groups[offset + i];
                        int position = group.SnapshotPosition;
                        if (position < 0) continue;
                        if (group.Name == hashCollection)
                        {
                            commands.HashFields(StoragePrefix + RedisIndexValue.KeySegment(group.Name) + ":fields", group.Conditions, group.Writes);
                            continue;
                        }
                        if (!await group.Container.PrepareBatch(store, group.Conditions, group.Writes, commands, cancellationToken,
                                position == 0 ? null : snapshots[position - 1]).NoSync()) return false;
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                foreach (var increment in increments)
                    commands.Increment(GetCounterKey(increment.Name), increment);
                // Observe the commit outcome even if cancellation arrives after submission.
                long outcome = (long)await commands.Execute(store).NoSync();
                if (outcome == 1) return true;
                if (outcome == -1)
                {
                    BatchConflicts.Add(1, new KeyValuePair<string, object?>("condition", "document_at_commit"));
                    return false;
                }
                BatchConflicts.Add(1, new KeyValuePair<string, object?>("condition", "schema_or_version"));
                if (attempt >= 127) throw new TimeoutException("The Librarian batch repeatedly conflicted with concurrent writes.");
                // A stale schema hint needs a fresh snapshot immediately. Keep jitter for
                // version contention and repeated schema changes.
                if (outcome != -2 || attempt != 0)
                    await Task.Delay(Random.Shared.Next(1, 10), cancellationToken).NoSync();
            }
        }
        finally { EndBatch(); }
    }
}
