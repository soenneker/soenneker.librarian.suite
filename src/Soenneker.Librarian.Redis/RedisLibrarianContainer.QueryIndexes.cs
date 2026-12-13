using System;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using StackExchange.Redis;

namespace Soenneker.Librarian.Redis;

public sealed partial class RedisLibrarianContainer
{
    private static bool IsEquality(RedisQueryFilter filter) =>
        filter.Operation == "term" && filter.Minimum[0] == '[' && filter.Maximum.Length == filter.Minimum.Length + 1 &&
        filter.Maximum[^1] == '~' && filter.Maximum.AsSpan(0, filter.Minimum.Length).SequenceEqual(filter.Minimum);

    private const string EqualityCountScript = """
        if redis.call('SISMEMBER', KEYS[1], ARGV[1]) == 0 then return -1 end
        return redis.call('SCARD', KEYS[2])
        """;

    // An equality range has one encoded value prefix, so lexicographic order is ID order.
    // Other unordered ranges still need the general plan to sort across distinct values.
    private const string EqualityPageScript = """
        if redis.call('SISMEMBER', KEYS[1], ARGV[1]) == 0 then return false end
        local ids = redis.call('ZRANGEBYLEX', KEYS[3], ARGV[2], ARGV[3], 'LIMIT', ARGV[4], ARGV[5])
        if #ids == 0 then return {false, ids} end
        -- The lower bound starts with an extra "[". Lua offsets are one-based.
        for i, member in ipairs(ids) do ids[i] = string.sub(member, #ARGV[2]) end
        return {redis.call('GET', KEYS[2]), ids}
        """;

    private async ValueTask<RedisResult> ExecuteTerm(IDatabase store, RedisQueryPlan plan, RedisQueryFilter term, CancellationToken token)
    {
        string path = term.Path!;
        bool countBucket = plan.CountOnly && IsEquality(term);
        RedisKey index = countBucket ? Bucket(path, term.Minimum[1..^1]) : Index(path);
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (plan.CountOnly)
            {
                long count = (long)await store.ScriptEvaluateAsync(countBucket ? EqualityCountScript : CountIndexScript,
                    [Schema, index], countBucket ? [path] : [path, term.Minimum, term.Maximum]).WaitAsync(token).NoSync();
                if (count >= 0) return RedisResult.Create(Math.Min(plan.Take, Math.Max(0, count - plan.Skip)));
            }
            else
            {
                RedisResult snapshot = await store.ScriptEvaluateAsync(EqualityPageScript, [Schema, Version, index],
                    [path, term.Minimum, term.Maximum, plan.Skip, plan.Take]).WaitAsync(token).NoSync();
                if (!snapshot.IsNull)
                {
                    var parts = (RedisResult[])snapshot!;
                    var ids = (string[])parts[1]!;
                    RedisResult? documents = await ReadQueryDocuments(store, (RedisValue)parts[0], ids, token).NoSync();
                    if (documents is not null) return documents;
                    await RetryIndexConflict(attempt, token).NoSync();
                    continue;
                }
            }
            if (attempt != 0) await RetryIndexConflict(attempt, token).NoSync();
            await EnsureIndex(path, token).NoSync();
        }
    }

    private async ValueTask<RedisResult?> ReadQueryDocuments(IDatabase store, RedisValue version, string[] ids, CancellationToken token)
    {
        if (ids.Length == 0) return RedisResult.Create(Array.Empty<RedisValue>());
        if (ids.Length > 128)
        {
            RedisValue[]? rows = await ReadFields(store, version, ids, ["json"], token).NoSync();
            return rows is null ? null : RedisResult.Create(rows);
        }
        // Keep the original Redis result for single-window pages, avoiding a second set of row wrappers.
        token.ThrowIfCancellationRequested();
        var keys = new RedisKey[ids.Length + 1];
        keys[0] = Version;
        for (int i = 0; i < ids.Length; i++) keys[i + 1] = Document(ids[i]);
        RedisResult result = await store.ScriptEvaluateAsync(FieldsSnapshotScript, keys,
            [version.IsNull ? "0" : "1", version.IsNull ? "" : version, "json"]).WaitAsync(token).NoSync();
        return result.IsNull ? null : result;
    }

    private const string QueryIndexesScript = """
        local missing = {}
        for i = 2, #ARGV do
            if redis.call('SISMEMBER', KEYS[1], ARGV[i]) == 0 then missing[#missing + 1] = ARGV[i] end
        end
        local sorted = 1
        if ARGV[1] ~= '' then sorted = redis.call('SISMEMBER', KEYS[2], ARGV[1]) end
        return { missing, sorted }
        """;

    private async ValueTask EnsureQueryIndexes(IDatabase store, RedisQueryPlan plan, CancellationToken token)
    {
        if (plan.Paths.Count == 0) return;
        var arguments = new RedisValue[plan.Paths.Count + 1];
        arguments[0] = plan.Order ?? "";
        for (var i = 0; i < plan.Paths.Count; i++) arguments[i + 1] = plan.Paths[i];
        var result = (RedisResult[])(await store.ScriptEvaluateAsync(QueryIndexesScript, [Schema, SortSchema], arguments)
            .WaitAsync(token).NoSync())!;
        foreach (string path in (string[])result[0]!) await EnsureIndex(path, token).NoSync();
        if (plan.Order is not null && (long)result[1] == 0) await EnsureSortFields(store, plan.Order, token).NoSync();
    }
}
