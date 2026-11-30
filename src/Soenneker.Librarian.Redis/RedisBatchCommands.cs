using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using StackExchange.Redis;

namespace Soenneker.Librarian.Redis;

// All keys are explicit KEYS arguments and share the database's Redis Cluster hash tag.
internal sealed class RedisBatchCommands
{
    private const string Script = """
        local p = 1
        local guards = tonumber(ARGV[p])
        p = p + 1
        for i = 1, guards do
            local key, kind, expected = KEYS[tonumber(ARGV[p])], ARGV[p + 1], ARGV[p + 2]
            if kind == 'schema-empty' then
                if redis.call('SCARD', key) ~= 0 then return 0 end
            elseif kind == 'missing' or kind == 'value' then
                local actual = redis.call('HGET', key, 'json')
                if (kind == 'missing' and actual ~= false) or (kind == 'value' and actual ~= expected) then return -1 end
            else
                local actual = redis.call('GET', key)
                if (kind == '0' and actual ~= false) or (kind == '1' and actual ~= expected) then return 0 end
            end
            p = p + 3
        end
        -- Index deltas for a row precede its put/delete. Fold its hash field
        -- changes into the row write and bound Lua unpack even for wide schemas.
        local fields, removed
        while p <= #ARGV do
            local op = ARGV[p]
            p = p + 1
            if op == 'put' then
                local document, ids = KEYS[tonumber(ARGV[p])], KEYS[tonumber(ARGV[p + 1])]
                if removed then redis.call('HDEL', document, unpack(removed)) end
                local added
                if fields then
                    fields[#fields+1] = 'json'
                    fields[#fields+1] = ARGV[p+4]
                    fields[#fields+1] = 'revision'
                    fields[#fields+1] = ARGV[p+5]
                    added = redis.call('HSET', document, unpack(fields))
                else
                    added = redis.call('HSET', document, 'json', ARGV[p+4], 'revision', ARGV[p+5])
                end
                fields, removed = nil, nil
                -- A new row always adds its json field. An overwrite which adds
                -- no fields already has its original ID and container membership.
                if added > 0 and redis.call('HSETNX', document, 'id', ARGV[p + 3]) == 1 then
                    redis.call('SADD', ids, ARGV[p + 2])
                end
                p = p + 6
            elseif op == 'delete' then
                fields, removed = nil, nil
                redis.call('DEL', KEYS[tonumber(ARGV[p])])
                redis.call('SREM', KEYS[tonumber(ARGV[p + 1])], ARGV[p + 2])
                p = p + 3
            elseif op == 'index' or op == 'drop-index' then
                local document = KEYS[tonumber(ARGV[p])]
                local index, distinct, present = KEYS[tonumber(ARGV[p + 1])], KEYS[tonumber(ARGV[p + 2])], KEYS[tonumber(ARGV[p + 3])]
                local field, sortField, id, old, next = ARGV[p + 6], ARGV[p + 7], ARGV[p + 8], ARGV[p + 9], ARGV[p + 10]
                if old ~= '' then
                    local bucket = KEYS[tonumber(ARGV[p + 4])]
                    redis.call('ZREM', index, old .. '!' .. id)
                    redis.call('SREM', bucket, id)
                    if redis.call('SCARD', bucket) == 0 then redis.call('ZREM', distinct, old) end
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
                    redis.call('ZADD', distinct, 0, next)
                    redis.call('SADD', KEYS[tonumber(ARGV[p + 5])], id)
                    if old == '' then redis.call('SADD', present, id) end
                end
                p = p + 11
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

    private int Key(RedisKey key)
    {
        if (_keyIndexes.TryGetValue(key, out int index)) return index;
        index = _keys.Count + 1;
        _keys.Add(key);
        _keyIndexes.Add(key, index);
        return index;
    }

    internal void Version(RedisKey key, RedisValue expected, bool changed)
    {
        int index = Key(key);
        _guards.Add(index);
        _guards.Add(expected.IsNull ? "0" : "1");
        _guards.Add(expected.IsNull ? "" : expected);
        if (changed) { _commands.Add("version"); _commands.Add(index); }
    }

    internal void Condition(RedisKey key, string? expected)
    {
        _guards.Add(Key(key));
        _guards.Add(expected is null ? "missing" : "value");
        _guards.Add(expected ?? "");
    }

    internal void UnindexedWrite(RedisKey schema, RedisKey version)
    {
        _guards.Add(Key(schema));
        _guards.Add("schema-empty");
        _guards.Add("");
        _commands.Add("version");
        _commands.Add(Key(version));
    }

    internal void Write(RedisKey document, RedisKey ids, string normalized, string id, string? value, string? revision = null)
    {
        _commands.Add(value is null ? "delete" : "put");
        _commands.Add(Key(document));
        _commands.Add(Key(ids));
        _commands.Add(normalized);
        if (value is not null) { _commands.Add(id); _commands.Add(value); _commands.Add(revision ?? Guid.NewGuid().ToString()); }
    }

    internal void Index(RedisKey document, RedisKey index, RedisKey distinct, RedisKey present,
        RedisKey oldBucket, RedisKey newBucket, string field, string sortField, string id, string? old, string? next, bool deleting)
    {
        _commands.Add(deleting ? "drop-index" : "index");
        _commands.Add(Key(document));
        _commands.Add(Key(index));
        _commands.Add(Key(distinct));
        _commands.Add(Key(present));
        _commands.Add(old is null ? 0 : Key(oldBucket));
        _commands.Add(next is null ? 0 : Key(newBucket));
        _commands.Add(field);
        _commands.Add(sortField);
        _commands.Add(id);
        _commands.Add(old ?? "");
        _commands.Add(next ?? "");
    }

    internal Task<RedisResult> Execute(IDatabase store)
    {
        var arguments = new RedisValue[1 + _guards.Count + _commands.Count];
        arguments[0] = _guards.Count / 3;
        _guards.CopyTo(arguments, 1);
        _commands.CopyTo(arguments, 1 + _guards.Count);
        return store.ScriptEvaluateAsync(Script, _keys.ToArray(), arguments);
    }
}
