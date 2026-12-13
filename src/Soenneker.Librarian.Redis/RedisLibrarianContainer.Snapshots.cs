using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using StackExchange.Redis;

namespace Soenneker.Librarian.Redis;

public sealed partial class RedisLibrarianContainer
{
    private const string MembersSnapshotScript = """
        return { redis.call('GET', KEYS[1]), redis.call('SMEMBERS', KEYS[2]) }
        """;

    private const string FieldsSnapshotScript = """
        local version = redis.call('GET', KEYS[1])
        if ARGV[1] == '0' then
            if version ~= false then return false end
        elseif version ~= ARGV[2] then
            return false
        end
        local result = {}
        for i = 2, #KEYS do
            for j = 3, #ARGV do
                result[#result + 1] = redis.call('HGET', KEYS[i], ARGV[j])
            end
        end
        return result
        """;

    // Every document key is declared before execution; the version guard joins bounded reads
    // into one snapshot without depending on a server-wide Lua lock or SORT GET patterns.
    private async ValueTask<RedisResult?> ReadFields(IDatabase store, RedisValue version, IReadOnlyList<string> ids,
        string[] fields, CancellationToken token, int window = 128)
    {
        if (ids.Count == 0) return RedisResult.Create(Array.Empty<RedisResult>());
        var values = ids.Count > window ? new RedisResult[checked(ids.Count * fields.Length)] : null;
        var arguments = new RedisValue[fields.Length + 2];
        arguments[0] = version.IsNull ? "0" : "1";
        arguments[1] = version.IsNull ? "" : version;
        for (var i = 0; i < fields.Length; i++) arguments[i + 2] = fields[i];
        for (var start = 0; start < ids.Count; start += window)
        {
            token.ThrowIfCancellationRequested();
            int length = Math.Min(window, ids.Count - start);
            var keys = new RedisKey[length + 1];
            keys[0] = Version;
            for (var i = 0; i < length; i++) keys[i + 1] = Document(ids[start + i]);
            RedisResult result = await store.ScriptEvaluateAsync(FieldsSnapshotScript, keys, arguments).WaitAsync(token).NoSync();
            if (result.IsNull) return null;
            if (values is null) return result;
            ((RedisResult[])result!).CopyTo(values, start * fields.Length);
        }
        return RedisResult.Create(values!);
    }

    private async ValueTask<(RedisValue Version, string[] Ids, RedisResult[] Values)> ReadSetFields(
        IDatabase store, RedisKey set, string[] fields, CancellationToken token, int window = 128)
    {
        for (var attempt = 0; ; attempt++)
        {
            var snapshot = (RedisResult[])(await store.ScriptEvaluateAsync(MembersSnapshotScript, [Version, set])
                .WaitAsync(token).NoSync())!;
            var ids = (string[])snapshot[1]!;
            Array.Sort(ids, StringComparer.Ordinal);
            var version = (RedisValue)snapshot[0];
            RedisResult? values = await ReadFields(store, version, ids, fields, token, window).NoSync();
            if (values is not null) return (version, ids, (RedisResult[])values!);
            await RetryIndexConflict(attempt, token).NoSync();
        }
    }
}
