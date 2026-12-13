using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Soenneker.Librarian.Abstractions.Transactions;
using StackExchange.Redis;

namespace Soenneker.Librarian.Redis;

// All keys are explicit KEYS arguments and share the database's Redis Cluster hash tag.
internal sealed class RedisBatchCommands(bool compactStorage)
{
    internal bool CompactStorage => compactStorage;

    private const string Script = """
        local p = 1
        local guards = tonumber(ARGV[p])
        local absent
        local emptyKeys, emptyKinds, versionKeys, versions
        p = p + 1
        for i = 1, guards do
            local key, kind, expected = KEYS[tonumber(ARGV[p])], ARGV[p + 1], ARGV[p + 2]
            if kind == 'indexed-insert' then
                local n = tonumber(expected)
                local paths = redis.call('SMEMBERS', key)
                if #paths ~= n then return -2 end
                for j = 1, n do
                    if paths[j] ~= ARGV[p+3+j] then return -2 end
                end
                local doc = KEYS[tonumber(ARGV[p+3])]
                if redis.call('EXISTS', doc) ~= 0 then
                    if redis.call('HGET', doc, 'json') then return -1 end
                    -- A partial hash needs the full snapshot to reconcile existing fields.
                    return 0
                end
                p = p + 1 + n
            elseif kind == 'indexed-row' or kind == 'indexed-mutation' then
                local n = tonumber(expected)
                local paths = redis.call('SMEMBERS', key)
                if #paths ~= n then return -2 end
                local doc = KEYS[tonumber(ARGV[p+3])]
                local mutation = kind == 'indexed-mutation'
                local fields = {mutation and 'revision' or 'json', 'id'}
                for j = 1, n do
                    local i = p+5+(j-1)*3
                    if paths[j] ~= ARGV[i] then return -2 end
                    fields[j+2] = ARGV[i+1]
                end
                local row = redis.call('HMGET', doc, unpack(fields))
                if mutation then
                    if redis.call('HEXISTS', doc, 'json') == 0 then return 0 end
                    if ARGV[p+4] ~= '' and row[1] ~= ARGV[p+4] then return -1 end
                elseif row[1] ~= ARGV[p+4] then return -1 end
                if not row[2] then return 0 end
                for j = 1, n do
                    if (row[j+2] or '') ~= ARGV[p+7+(j-1)*3] then return 0 end
                end
                p = p + 2 + 3*n
            elseif kind == 'hash' then
                local n = tonumber(expected)
                local actual = redis.call('HMGET', key, unpack(ARGV, p+3, p+2+n))
                local value = p+3+n
                for j = 1, n do
                    if ARGV[value] == '0' then
                        if actual[j] ~= false then return -1 end
                    elseif actual[j] ~= ARGV[value+1] then return -1 end
                    value = value + 2
                end
                p = p + 3*n
            elseif kind == 'schema-empty' or kind == 'missing' then
                emptyKeys = emptyKeys or {}
                emptyKinds = emptyKinds or {}
                emptyKeys[#emptyKeys+1] = key
                emptyKinds[#emptyKeys] = kind
            elseif kind == 'value' then
                local actual = redis.call('HGET', key, 'json')
                if actual ~= expected then return -1 end
            elseif kind == '0' then
                -- GET also rejects a malformed version key before any writes.
                if redis.call('GET', key) ~= false then return 0 end
            else
                versionKeys = versionKeys or {}
                versions = versions or {}
                versionKeys[#versionKeys+1] = key
                versions[#versionKeys] = expected
            end
            p = p + 3
        end
        if emptyKeys then
            for first = 1, #emptyKeys, 64 do
                local last = math.min(first+63, #emptyKeys)
                -- Redis removes empty sets. In the common case one EXISTS proves
                -- both the empty schemas and the missing documents.
                local allMissing = redis.call('EXISTS', unpack(emptyKeys, first, last)) == 0
                for j = first, last do
                    local key = emptyKeys[j]
                    if emptyKinds[j] == 'schema-empty' then
                        if not allMissing and redis.call('SCARD', key) ~= 0 then return -2 end
                    elseif allMissing or redis.call('EXISTS', key) == 0 then
                        absent = absent or {}
                        absent[key] = true
                    elseif redis.call('HGET', key, 'json') ~= false then return -1 end
                end
            end
        end
        if versionKeys then
            for first = 1, #versionKeys, 64 do
                local last = math.min(first+63, #versionKeys)
                local actual = redis.call('MGET', unpack(versionKeys, first, last))
                for j = first, last do
                    if actual[j-first+1] ~= versions[j] then return 0 end
                end
            end
        end
        -- Index deltas for a row precede its put/delete. Fold its hash field
        -- changes into the row write and bound Lua unpack even for wide schemas.
        local fields, removed
        while p <= #ARGV do
            local op = ARGV[p]
            p = p + 1
            if op == 'hash-set' or op == 'hash-delete' then
                local key, n = KEYS[tonumber(ARGV[p])], tonumber(ARGV[p+1])
                redis.call(op == 'hash-set' and 'HSET' or 'HDEL', key, unpack(ARGV, p+2, p+1+n))
                p = p + 2 + n
            elseif op == 'put' or op == 'insert' or op == 'update' then
                local document = KEYS[tonumber(ARGV[p])]
                local payload = op == 'update' and p+1 or p+4
                if removed then redis.call('HDEL', document, unpack(removed)) end
                if op == 'put' and absent and absent[document] then op = 'insert' end
                if op == 'insert' then
                    fields = fields or {}
                    fields[#fields+1] = 'id'
                    fields[#fields+1] = ARGV[p+3]
                end
                local added
                if fields then
                    fields[#fields+1] = 'json'
                    fields[#fields+1] = ARGV[payload]
                    fields[#fields+1] = 'revision'
                    fields[#fields+1] = ARGV[payload+1]
                    added = redis.call('HSET', document, unpack(fields))
                else
                    added = redis.call('HSET', document, 'json', ARGV[payload], 'revision', ARGV[payload+1])
                end
                fields, removed = nil, nil
                -- A new row always adds its json field. An overwrite which adds
                -- no fields already has its original ID and container membership.
                if op == 'insert' or (op == 'put' and added > 0 and redis.call('HSETNX', document, 'id', ARGV[p + 3]) == 1) then
                    redis.call('SADD', KEYS[tonumber(ARGV[p+1])], ARGV[p+2])
                end
                p = payload + 2
            elseif op == 'delete' then
                fields, removed = nil, nil
                redis.call('DEL', KEYS[tonumber(ARGV[p])])
                redis.call('SREM', KEYS[tonumber(ARGV[p + 1])], ARGV[p + 2])
                p = p + 3
            elseif op == 'index' or op == 'drop-index' then
                local document = KEYS[tonumber(ARGV[p])]
                local index, present = KEYS[tonumber(ARGV[p + 1])], KEYS[tonumber(ARGV[p + 3])]
                local distinct = KEYS[tonumber(ARGV[p + 2])]
                local field, sortField, id, old, next = ARGV[p + 6], ARGV[p + 7], ARGV[p + 8], ARGV[p + 9], ARGV[p + 10]
                if old ~= '' then
                    local bucket = KEYS[tonumber(ARGV[p + 4])]
                    redis.call('ZREM', index, old .. '!' .. id)
                    redis.call('SREM', bucket, id)
                    if distinct and redis.call('SCARD', bucket) == 0 then redis.call('ZREM', distinct, old) end
                end
                if next == '' then
                    if op ~= 'drop-index' then
                        removed = removed or {}
                        removed[#removed+1] = field
                        removed[#removed+1] = sortField
                        if #removed >= 128 then redis.call('HDEL', document, unpack(removed)); removed = nil end
                    end
                    redis.call('SREM', present, id)
                else
                    local member = next .. '!' .. id
                    fields = fields or {}
                    fields[#fields+1] = field
                    fields[#fields+1] = next
                    fields[#fields+1] = sortField
                    fields[#fields+1] = member
                    if #fields >= 128 then redis.call('HSET', document, unpack(fields)); fields = nil end
                    redis.call('ZADD', index, 0, member)
                    if distinct then redis.call('ZADD', distinct, 0, next) end
                    redis.call('SADD', KEYS[tonumber(ARGV[p + 5])], id)
                    if old == '' then redis.call('SADD', present, id) end
                end
                p = p + 11
            elseif op == 'increment' then
                local key = KEYS[tonumber(ARGV[p])]
                local result = redis.call('BITFIELD', key, 'INCRBY', 'i32', ARGV[p+1], ARGV[p+2])
                if result[1] == tonumber(ARGV[p+2]) then redis.call('PEXPIREAT', key, ARGV[p+3]) end
                p = p + 4
            elseif op == 'versions' then
                local revision, n = ARGV[p], tonumber(ARGV[p+1])
                local pairs = {}
                for j = 1, n do
                    pairs[2*j-1] = KEYS[tonumber(ARGV[p+1+j])]
                    pairs[2*j] = revision
                end
                redis.call('MSET', unpack(pairs))
                p = p + 2 + n
            elseif op == 'version' then
                redis.call('INCR', KEYS[tonumber(ARGV[p])])
                p = p + 1
            end
        end
        return 1
        """;

    private readonly List<RedisKey> _keys = [];
    private readonly Dictionary<RedisKey, int> _keyIndexes = [];
    private readonly List<RedisValue> _guards = [];
    private readonly List<RedisValue> _commands = [];
    private int _guardCount;
    private List<int>? _versionKeys;

    // Execute copies both argument arrays. Retain only bounded scratch space, never document data.
    internal bool Reset()
    {
        if (_keys.Capacity > 256 || _guards.Capacity > 512 || _commands.Capacity > 1024) return false;
        _keys.Clear();
        _keyIndexes.Clear();
        _guards.Clear();
        _commands.Clear();
        _versionKeys?.Clear();
        _guardCount = 0;
        return true;
    }

    private void ChangeVersion(int key)
    {
        if (compactStorage)
            (_versionKeys ??= []).Add(key);
        else
        {
            _commands.Add("version");
            _commands.Add(key);
        }
    }

    internal void HashFields(RedisKey key, List<LibrarianCondition> conditions, List<LibrarianWrite> writes)
    {
        int index = Key(key);
        for (int start = 0; start < conditions.Count; start += 64)
        {
            int count = Math.Min(64, conditions.Count - start);
            _guards.Add(index);
            _guards.Add("hash");
            _guards.Add(count);
            for (int j = start; j < start + count; j++) _guards.Add(conditions[j].Id.ToUpperInvariant());
            for (int j = start; j < start + count; j++)
            {
                string? expected = conditions[j].ExpectedValue;
                _guards.Add(expected is null ? "0" : "1");
                _guards.Add(expected ?? "");
            }
            _guardCount++;
        }
        for (int i = 0; i < writes.Count;)
        {
            bool remove = writes[i].Value is null;
            _commands.Add(remove ? "hash-delete" : "hash-set");
            _commands.Add(index);
            int count = _commands.Count;
            _commands.Add(0);
            do
            {
                var write = writes[i++];
                _commands.Add(write.Id.ToUpperInvariant());
                if (!remove) _commands.Add(write.Value!);
            } while (i < writes.Count && (writes[i].Value is null) == remove && _commands.Count - count < 128);
            _commands[count] = _commands.Count - count - 1;
        }
    }

    private int Key(RedisKey key)
    {
        if (_keyIndexes.TryGetValue(key, out int index)) return index;
        index = _keys.Count + 1;
        _keys.Add(key);
        _keyIndexes.Add(key, index);
        return index;
    }

    internal void IndexedInsert(RedisKey schema, RedisKey version, RedisKey document, RedisBatchIndex[] paths)
    {
        _guardCount++;
        _guards.Add(Key(schema));
        _guards.Add("indexed-insert");
        _guards.Add(paths.Length);
        _guards.Add(Key(document));
        foreach (RedisBatchIndex path in paths) _guards.Add(path.Path);
        ChangeVersion(Key(version));
    }

    // Follow with one IndexedField per path. Guards are serialized separately from writes.
    internal void BeginIndexedRow(RedisKey schema, RedisKey version, RedisKey document, string expected,
        int pathCount, bool mutation = false)
    {
        _guardCount++;
        _guards.Add(Key(schema));
        _guards.Add(mutation ? "indexed-mutation" : "indexed-row");
        _guards.Add(pathCount);
        _guards.Add(Key(document));
        _guards.Add(expected);
        ChangeVersion(Key(version));
    }

    internal void IndexedField(RedisBatchIndex path, string? previous)
    {
        _guards.Add(path.Path);
        _guards.Add(path.Field);
        _guards.Add(previous ?? "");
    }

    internal void Version(RedisKey key, RedisValue expected, bool changed)
    {
        int index = Key(key);
        _guardCount++;
        _guards.Add(index);
        _guards.Add(expected.IsNull ? "0" : "1");
        _guards.Add(expected.IsNull ? "" : expected);
        if (changed) ChangeVersion(index);
    }

    internal void Condition(RedisKey key, string? expected)
    {
        _guardCount++;
        _guards.Add(Key(key));
        _guards.Add(expected is null ? "missing" : "value");
        _guards.Add(expected ?? "");
    }

    internal void UnindexedWrite(RedisKey schema, RedisKey version)
    {
        _guardCount++;
        _guards.Add(Key(schema));
        _guards.Add("schema-empty");
        _guards.Add("");
        ChangeVersion(Key(version));
    }

    internal void Write(RedisKey document, RedisKey ids, string normalized, string id, string? value, string? revision = null, bool? hasId = null)
    {
        _commands.Add(value is null ? "delete" : hasId switch { true => "update", false => "insert", null => "put" });
        _commands.Add(Key(document));
        // A guarded update already proved that the original ID exists.
        if (value is null || hasId != true)
        {
            _commands.Add(Key(ids));
            _commands.Add(normalized);
            if (value is not null) _commands.Add(id);
        }
        if (value is not null)
        {
            _commands.Add(value);
            _commands.Add(revision ?? Guid.NewGuid().ToString());
        }
    }

    internal void Index(RedisKey document, RedisKey index, RedisKey distinct, RedisKey present,
        RedisKey oldBucket, RedisKey newBucket, string field, string sortField, string id, string? old, string? next, bool deleting)
    {
        _commands.Add(deleting ? "drop-index" : "index");
        _commands.Add(Key(document));
        _commands.Add(Key(index));
        _commands.Add(compactStorage ? 0 : Key(distinct));
        _commands.Add(Key(present));
        _commands.Add(old is null ? 0 : Key(oldBucket));
        _commands.Add(next is null ? 0 : Key(newBucket));
        _commands.Add(field);
        _commands.Add(sortField);
        _commands.Add(id);
        _commands.Add(old ?? "");
        _commands.Add(next ?? "");
    }

    internal void Increment(RedisKey key, RedisCounterIncrement increment)
    {
        _commands.Add("increment");
        _commands.Add(Key(key));
        _commands.Add(increment.Slot * 32);
        _commands.Add(increment.Amount);
        _commands.Add(increment.ExpiresAtUnixMilliseconds);
    }

    internal Task<RedisResult> Execute(IDatabase store)
    {
        if (_versionKeys is { Count: > 0 } keys)
        {
            string revision = Guid.NewGuid().ToString("N");
            for (int offset = 0; offset < keys.Count; offset += 64)
            {
                int count = Math.Min(keys.Count - offset, 64);
                _commands.Add("versions");
                _commands.Add(revision);
                _commands.Add(count);
                for (int j = 0; j < count; j++) _commands.Add(keys[offset + j]);
            }
        }
        var arguments = new RedisValue[1 + _guards.Count + _commands.Count];
        arguments[0] = _guardCount;
        _guards.CopyTo(arguments, 1);
        _commands.CopyTo(arguments, 1 + _guards.Count);
        return store.ScriptEvaluateAsync(Script, _keys.ToArray(), arguments);
    }
}
