using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Librarian.Abstractions.Transactions;
using StackExchange.Redis;

namespace Soenneker.Librarian.Redis;

public sealed partial class RedisLibrarianContainer
{
    private volatile RedisBatchIndex[]? _lastBatchSchema;

    private RedisBatchIndex[]? RememberSchema(string[] paths)
    {
        // The single-row optimization is bounded. Always verify its hint at commit.
        if (paths.Length > 32) { return _lastBatchSchema = null; }
        var cached = _lastBatchSchema;
        if (cached?.Length == paths.Length)
        {
            int i = 0;
            while (i < paths.Length && cached[i].Path == paths[i]) i++;
            if (i == paths.Length) return cached;
        }
        return _lastBatchSchema = Array.ConvertAll(paths, path => new RedisBatchIndex(_prefix, path, _database.UseCompactStorage));
    }

    internal RedisKey BatchDocument(string id) => Document(Id(id));

    internal const string PrepareBatchScript = """
        local function prepare(k, a, conditions, writes)
            local paths = redis.call('SMEMBERS', KEYS[k + 1])
            -- Empty schemas use exact document guards in the commit script.
            if #paths == 0 then return {false, paths} end
            local fields, rows, position
            if #paths <= 128 then
                fields = {}
                for i, path in ipairs(paths) do
                    if string.find(path, '[^A-Za-z0-9._%-]') then fields = nil; break end
                    fields[i] = 'index:' .. path
                end
            end
            if fields then
                fields[#paths+1] = 'id'
                rows = {}
                if conditions > 0 then
                    position = {}
                    for i = 1, writes do position[KEYS[k + 1 + conditions + i]] = i end
                end
            end
            for i = 1, conditions do
                local key = KEYS[k + 1 + i]
                local p = a + (i - 1) * 2
                local row = position and position[key]
                local value
                if row then
                    fields[#paths+2] = 'json'
                    local values = redis.call('HMGET', key, unpack(fields))
                    value = values[#paths+2]
                    -- Keep the identity decision under the same container version fence.
                    values[#paths+1] = values[#paths+1] and 1 or 0
                    values[#paths+2], fields[#paths+2] = nil, nil
                    rows[row] = values
                else
                    value = redis.call('HGET', key, 'json')
                end
                if ARGV[p] == '0' then
                    if value ~= false then return {i} end
                elseif value ~= ARGV[p + 1] then
                    return {i}
                end
            end
            if not fields then return {false, paths} end
            for i = 1, writes do
                if not rows[i] then
                    local values = redis.call('HMGET', KEYS[k + 1 + conditions + i], unpack(fields))
                    values[#paths+1] = values[#paths+1] and 1 or 0
                    rows[i] = values
                end
            end
            return {false, paths, rows}
        end
        local snapshots, k, a = {}, 1, 1
        local versionKeys, indexedRows = {}, {}
        while k <= #KEYS do
            local conditions, writes = tonumber(ARGV[a]), tonumber(ARGV[a+1])
            local row = prepare(k, a + 2, conditions, writes)
            snapshots[#snapshots + 1] = row
            if row[2] and #row[2] > 0 then
                versionKeys[#versionKeys+1] = KEYS[k]
                indexedRows[#versionKeys] = row
            end
            k = k + 2 + conditions + writes
            a = a + 2 + 2 * conditions
        end
        if #versionKeys > 0 then
            local versions = redis.call('MGET', unpack(versionKeys))
            for i, row in ipairs(indexedRows) do row[1] = versions[i] end
        end
        return snapshots
        """;

    private const string ReadIndexFieldsScript = """
        local result = {}
        for i = 1, #KEYS do
            result[i] = redis.call('HMGET', KEYS[i], unpack(ARGV))
        end
        return result
        """;

    internal bool NeedsBatchSnapshot(int writes, bool firstAttempt) => writes != 0 && !(firstAttempt && _lastBatchSchema is { Length: 0 });

    // Execute copies the key and argument arrays before returning its task. Release
    // the builder immediately so pipelined writes can reuse the same bounded slot.
    [ThreadStatic] private static RedisBatchCommands? _mutationCommands;

    private RedisBatchCommands TakeMutationCommands()
    {
        RedisBatchCommands? commands = _mutationCommands;
        _mutationCommands = null;
        return commands is not null && commands.CompactStorage == _database.UseCompactStorage
            ? commands : new RedisBatchCommands(_database.UseCompactStorage);
    }

    private static Task<RedisResult> ExecuteMutation(IDatabase store, RedisBatchCommands commands)
    {
        Task<RedisResult> task = commands.Execute(store);
        if (commands.Reset()) _mutationCommands = commands;
        return task;
    }

    private RedisBatchCommands? PrepareIndexedInsert(RedisBatchIndex[] paths, string id, string normalized, string value)
    {
        RedisBatchCommands commands = TakeMutationCommands();
        RedisKey document = Document(normalized);
        commands.IndexedInsert(Schema, Version, document, paths);
        try
        {
            using JsonDocument json = JsonDocument.Parse(value);
            foreach (RedisBatchIndex path in paths)
            {
                string? next = RedisIndexValue.Read(json.RootElement, path.Path);
                if (next is not null)
                    commands.Index(document, path.Index, path.Distinct, path.Present, default, path.Bucket(next),
                        path.Field, path.SortField, normalized, null, next, false);
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            // An existing ID takes precedence over validating the new document.
            return null;
        }
        commands.Write(document, Ids, normalized, id, value, hasId: false);
        return commands;
    }

    private bool TryPrepareMutation(RedisBatchCommands commands, RedisKey document, string normalized, string id,
        string? value, string? expected, RedisBatchIndex[] paths, RedisResult[]? row, RedisValue[] args, bool reuse,
        RedisValue[]? prior = null)
    {
        if (row is not null && (int)row[paths.Length] == 0) return false;

        using JsonDocument? json = reuse || value is null ? null : JsonDocument.Parse(value);
        commands.BeginIndexedRow(Schema, Version, document, expected ?? "", paths.Length, mutation: true);
        for (int i = 0; i < paths.Length; i++)
        {
            RedisBatchIndex path = paths[i];
            string? old = prior is null ? (string?)row![i] : (string?)prior[9 + 3 * i];
            if (old == "") old = null;
            commands.IndexedField(path, old);
            string? next = reuse ? (string?)args[9 + 3 * i] : json is null ? null : RedisIndexValue.Read(json.RootElement, path.Path);
            if (next == "") next = null;
            if (old == next) continue;
            commands.Index(document, path.Index, path.Distinct, path.Present, path.Bucket(old), path.Bucket(next),
                path.Field, path.SortField, normalized, old, next, value is null);
        }
        commands.Write(document, Ids, normalized, id, value, (string?)args[4], hasId: true);
        return true;
    }

    // For a guarded update the caller already supplied the old JSON. Propose its index
    // deltas locally, then verify the schema, old fields and exact JSON inside the commit.
    internal bool TryPrepareIndexedRow(List<LibrarianCondition> conditions, List<LibrarianWrite> writes, RedisBatchCommands commands)
    {
        return _lastBatchSchema is { Length: > 0 } paths && TryPrepareIndexedRow(conditions, writes, commands, paths, null);
    }

    private bool TryPrepareIndexedRow(List<LibrarianCondition> conditions, List<LibrarianWrite> writes,
        RedisBatchCommands commands, RedisBatchIndex[] paths, RedisResult[]? rows)
    {
        if (writes.Count != 1 || conditions.Count != 1 || conditions[0].Id != writes[0].Id)
            return false;

        ObjectDisposedException.ThrowIf(_disposed.Value, this);
        LibrarianWrite write = writes[0];
        string? expected = conditions[0].ExpectedValue;
        // After a schema refresh, fence the observed row instead of the whole container.
        // Inserts and partial hashes still need the versioned snapshot for reconciliation.
        var observed = rows is null ? null : (RedisResult[])rows[0]!;
        if (observed is not null && (expected is null || (int)observed[paths.Length] == 0)) return false;
        var previous = expected is null ? null : new string?[paths.Length];
        var next = new string?[paths.Length];
        try
        {
            using JsonDocument? old = expected is null || observed is not null ? null : JsonDocument.Parse(expected);
            using JsonDocument? updated = write.Value is null ? null : JsonDocument.Parse(write.Value);
            for (int i = 0; i < paths.Length; i++)
            {
                if (observed is not null) previous![i] = (string?)observed[i];
                else if (old is not null) previous![i] = RedisIndexValue.Read(old.RootElement, paths[i].Path);
                next[i] = updated is null ? null : RedisIndexValue.Read(updated.RootElement, paths[i].Path);
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            // The stored condition may already be false. Let the snapshot path check it first.
            return false;
        }

        string id = Id(write.Id);
        RedisKey document = Document(id);
        if (expected is null)
            commands.IndexedInsert(Schema, Version, document, paths);
        else
            commands.BeginIndexedRow(Schema, Version, document, expected, paths.Length);
        for (int i = 0; i < paths.Length; i++)
        {
            RedisBatchIndex path = paths[i];
            string? old = previous?[i];
            if (previous is not null) commands.IndexedField(path, old);
            if (old == next[i]) continue;
            commands.Index(document, path.Index, path.Distinct, path.Present, path.Bucket(old), path.Bucket(next[i]),
                path.Field, path.SortField, id, old, next[i], write.Value is null);
        }
        commands.Write(document, Ids, id, write.Id, write.Value, hasId: expected is not null);
        return true;
    }

    internal void AppendBatchRead(List<RedisKey> keys, List<RedisValue> arguments,
        List<LibrarianCondition> conditions, List<LibrarianWrite> writes)
    {
        keys.Add(Version);
        keys.Add(Schema);
        arguments.Add(conditions.Count);
        arguments.Add(writes.Count);
        foreach (LibrarianCondition condition in conditions)
        {
            keys.Add(BatchDocument(condition.Id));
            arguments.Add(condition.ExpectedValue is null ? "0" : "1");
            arguments.Add(condition.ExpectedValue ?? "");
        }
        foreach (LibrarianWrite write in writes) keys.Add(BatchDocument(write.Id));
    }

    internal async ValueTask<bool> PrepareBatch(IDatabase store, List<LibrarianCondition> conditions,
        List<LibrarianWrite> writes, RedisBatchCommands commands, CancellationToken token, RedisResult? snapshot)
    {
        ObjectDisposedException.ThrowIf(_disposed.Value, this);
        if (writes.Count == 0)
        {
            AddDocumentConditions();
            return true;
        }
        // The commit script checks SCARD before applying any writes. A remote index
        // creation forces a retry with a fresh schema snapshot.
        if (snapshot is null)
        {
            AddUnindexedWrites();
            return true;
        }
        var parts = (RedisResult[])snapshot!;
        if (parts.Length == 1)
        {
            RedisLibrarianDatabase.RecordConditionConflict(conditions[(int)parts[0] - 1]);
            return false;
        }
        var version = (RedisValue)parts[0];
        var paths = (string[])parts[1]!;
        RedisBatchIndex[]? schema = RememberSchema(paths);
        var rows = parts.Length == 3 ? (RedisResult[])parts[2]! : null;
        if (paths.Length == 0)
            AddUnindexedWrites();
        else if (schema is null || rows is null || !TryPrepareIndexedRow(conditions, writes, commands, schema, rows))
        {
            commands.Version(Version, version, changed: true);
            await PrepareWrites(store, writes, paths, commands, token, snapshotFields: rows).NoSync();
        }
        return true;

        void AddUnindexedWrites()
        {
            commands.UnindexedWrite(Schema, Version);
            AddDocumentConditions();
            for (int i = 0; i < writes.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                LibrarianWrite write = writes[i];
                string normalized = Id(write.Id);
                commands.Write(Document(normalized), Ids, normalized, write.Id, write.Value);
            }
        }

        void AddDocumentConditions()
        {
            foreach (LibrarianCondition condition in conditions)
                commands.Condition(BatchDocument(condition.Id), condition.ExpectedValue);
        }
    }

    private async ValueTask PrepareWrites(IDatabase store, IReadOnlyList<LibrarianWrite> writes, string[] paths,
        RedisBatchCommands commands, CancellationToken token, string? revision = null, RedisResult[]? snapshotFields = null)
    {
        var documentKeys = new RedisKey[writes.Count];
        var ids = new string[writes.Count];
        for (var i = 0; i < writes.Count; i++) documentKeys[i] = Document(ids[i] = Id(writes[i].Id));
        var fields = new RedisValue[paths.Length];
        for (var i = 0; i < paths.Length; i++) fields[i] = Field(paths[i]);
        RedisResult[] previous = snapshotFields ?? (paths.Length == 0 ? [] : (RedisResult[])(await store.ScriptEvaluateAsync(
            ReadIndexFieldsScript, documentKeys, fields).WaitAsync(token).NoSync())!);
        for (var i = 0; i < writes.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            LibrarianWrite write = writes[i];
            string id = ids[i];
            using JsonDocument? json = write.Value is not null && paths.Length > 0 ? JsonDocument.Parse(write.Value) : null;
            RedisResult[] oldValues = paths.Length == 0 ? [] : (RedisResult[])previous[i]!;
            for (var j = 0; j < paths.Length; j++)
            {
                string path = paths[j];
                string? old = (string?)oldValues[j];
                string? next = json is null ? null : RedisIndexValue.Read(json.RootElement, path);
                AddIndexChange(commands, documentKeys[i], id, path, fields[j].ToString(), old, next, write.Value is null);
            }
            bool? hasId = oldValues.Length > paths.Length ? (int)oldValues[paths.Length] == 1 : null;
            commands.Write(documentKeys[i], Ids, id, write.Id, write.Value, revision, hasId);
        }
    }
    private void AddIndexChange(RedisBatchCommands commands, RedisKey document, string id, string path, string field,
        string? old, string? next, bool deleting)
    {
        if (old == next) return;
        commands.Index(document, Index(path), _database.UseCompactStorage ? default : Distinct(path), Present(path),
            old is null ? default : Bucket(path, old), next is null ? default : Bucket(path, next),
            field, SortField(path), id, old, next, deleting);
    }

}
