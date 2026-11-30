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
    private volatile bool _lastBatchSchemaWasEmpty;

    internal RedisKey BatchDocument(string id) => Document(Id(id));

    internal const string PrepareBatchScript = """
        local function prepare(k, a, conditions, writes)
            for i = 1, conditions do
                local value = redis.call('HGET', KEYS[k + 1 + i], 'json')
                local p = a + (i - 1) * 2
                if ARGV[p] == '0' then
                    if value ~= false then return {i} end
                elseif value ~= ARGV[p + 1] then
                    return {i}
                end
            end
            local paths = redis.call('SMEMBERS', KEYS[k + 1])
            local version = redis.call('GET', KEYS[k])
            if #paths == 0 or #paths > 128 then return {version, paths} end
            local fields = {}
            for i, path in ipairs(paths) do
                if string.find(path, '[^A-Za-z0-9._%-]') then return {version, paths} end
                fields[i] = 'index:' .. path
            end
            local rows = {}
            for i = 1, writes do
                rows[i] = redis.call('HMGET', KEYS[k + 1 + conditions + i], unpack(fields))
            end
            return {version, paths, rows}
        end
        local snapshots, k, a = {}, 1, 1
        while k <= #KEYS do
            local conditions, writes = tonumber(ARGV[a]), tonumber(ARGV[a+1])
            snapshots[#snapshots + 1] = prepare(k, a + 2, conditions, writes)
            k = k + 2 + conditions + writes
            a = a + 2 + 2 * conditions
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

    internal bool NeedsBatchSnapshot(int writes, bool firstAttempt) => writes != 0 && !(firstAttempt && _lastBatchSchemaWasEmpty);

    internal void AppendBatchRead(List<RedisKey> keys, List<RedisValue> arguments,
        LibrarianCondition[] conditions, LibrarianWrite[] writes)
    {
        keys.Add(Version);
        keys.Add(Schema);
        arguments.Add(conditions.Length);
        arguments.Add(writes.Length);
        foreach (LibrarianCondition condition in conditions)
        {
            keys.Add(BatchDocument(condition.Id));
            arguments.Add(condition.ExpectedValue is null ? "0" : "1");
            arguments.Add(condition.ExpectedValue ?? "");
        }
        foreach (LibrarianWrite write in writes) keys.Add(BatchDocument(write.Id));
    }

    internal async ValueTask<bool> PrepareBatch(IDatabase store, IReadOnlyList<LibrarianCondition> conditions,
        IReadOnlyList<LibrarianWrite> writes, RedisBatchCommands commands, CancellationToken token, RedisResult? snapshot)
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
        _lastBatchSchemaWasEmpty = paths.Length == 0;
        if (paths.Length == 0)
            AddUnindexedWrites();
        else
        {
            commands.Version(Version, version, changed: true);
            await PrepareWrites(store, writes, paths, commands, token, snapshotFields: parts.Length == 3 ? (RedisResult[])parts[2]! : null).NoSync();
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
        var sortFields = new string[paths.Length];
        for (var i = 0; i < paths.Length; i++) { fields[i] = Field(paths[i]); sortFields[i] = SortField(paths[i]); }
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
                string? old = oldValues[j].IsNull ? null : (string?)oldValues[j];
                string? next = json is null ? null : RedisIndexValue.Read(json.RootElement, path);
                if (string.Equals(old, next, StringComparison.Ordinal)) continue;
                commands.Index(documentKeys[i], Index(path), Distinct(path), Present(path),
                    old is null ? default : Bucket(path, old), next is null ? default : Bucket(path, next),
                    fields[j].ToString(), sortFields[j], id, old, next, deleting: write.Value is null);
            }
            commands.Write(documentKeys[i], Ids, id, write.Id, write.Value, revision);
        }
    }
}
