using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Atomics.ValueBools;
using Soenneker.Dtos.IdValuePair;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Librarian.Abstractions;
using Soenneker.Librarian.Abstractions.Queries;
using Soenneker.Librarian.Abstractions.Serialization;
using Soenneker.Utils.PooledStringBuilders;
using StackExchange.Redis;

namespace Soenneker.Librarian.Redis;

public sealed partial class RedisLibrarianContainer : ILibrarianContainer
{
    private readonly RedisLibrarianDatabase _database;
    private readonly string _prefix;
    private readonly ConcurrentDictionary<Type, object> _queryRoots = new();
    private ValueAtomicBool _disposed = new(false);
    private readonly RedisKey Version;
    private readonly RedisKey Schema;
    private readonly RedisKey SortSchema;
    private readonly RedisKey Ids;
    private RedisKey Document(string id) => _prefix + "document:" + id;
    private static string Field(string path) => "index:" + RedisIndexValue.KeySegment(path);
    private static string SortField(string path) => "sort:" + RedisIndexValue.KeySegment(path);
    private RedisKey Index(string path) => IndexedKey("index:", path);
    private RedisKey Distinct(string path) => IndexedKey("distinct:", path);
    private RedisKey Present(string path) => IndexedKey("present:", path);
    private RedisKey Bucket(string path, string value) => IndexedKey("bucket:", path, value);

    internal RedisLibrarianContainer(string name, RedisLibrarianDatabase database)
    {
        _database = database;
        // One readable namespace hash tag lets a transaction include multiple containers in Redis Cluster.
        _prefix = database.StoragePrefix + RedisIndexValue.KeySegment(name) + ":";
        Version = _prefix + "version";
        Schema = _prefix + "schema";
        SortSchema = _prefix + "sort-schema";
        Ids = _prefix + "ids";
    }

    private string IndexedKey(string kind, string path, string? value = null)
    {
        var builder = new PooledStringBuilder(checked(_prefix.Length + kind.Length + path.Length * 4 + (value is null ? 0 : value.Length + 1)));
        try
        {
            builder.Append(_prefix);
            builder.Append(kind);
            builder.Append(RedisIndexValue.KeySegment(path));
            if (value is not null)
            {
                builder.Append(':');
                builder.Append(value);
            }
            return builder.ToString();
        }
        finally { builder.Dispose(); }
    }

    private async ValueTask<IDatabase> Store(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed.Value, this);
        return await _database.GetStore(token).NoSync();
    }

    private static string Id(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return RedisIndexValue.KeySegment(id.ToUpperInvariant());
    }

    private Task ChangeVersion(ITransaction transaction) => _database.UseCompactStorage
        ? transaction.StringSetAsync(Version, Guid.NewGuid().ToString("N"))
        : transaction.StringIncrementAsync(Version);

    private ITransaction Transaction(IDatabase store, RedisValue version)
    {
        ITransaction transaction = store.CreateTransaction();
        transaction.AddCondition(version.IsNull ? Condition.KeyNotExists(Version) : Condition.StringEqual(Version, version));
        return transaction;
    }

    private static async ValueTask<bool> Commit(ITransaction transaction, List<Task> commands)
    {
        bool committed = await transaction.ExecuteAsync().NoSync();
        try { await Task.WhenAll(commands).NoSync(); }
        catch (TaskCanceledException) when (!committed) { }
        return committed;
    }

    private const string MutationSnapshotScript = """
        return { redis.call('GET', KEYS[1]), redis.call('SMEMBERS', KEYS[2]), redis.call('HGET', KEYS[3], 'json') }
        """;

    private async ValueTask<bool> Mutate(string mode, string id, string? document, CancellationToken token)
    {
        string normalized = Id(id);
        if (mode != "delete") ArgumentNullException.ThrowIfNull(document);
        IDatabase store = await Store(token).NoSync();
        RedisKey[] keys = [Version, Schema, Document(normalized)];
        Abstractions.Transactions.LibrarianWrite[] writes = [new("unused", id, document)];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var snapshot = (RedisResult[])(await store.ScriptEvaluateAsync(MutationSnapshotScript, keys).WaitAsync(token).NoSync())!;
            string? existing = snapshot[2].IsNull ? null : (string?)snapshot[2];
            if ((mode == "add" && existing is not null) || (mode == "update" && existing is null)) return false;
            if (mode == "delete" && existing is null) return true;
            var commands = new RedisBatchCommands(_database.UseCompactStorage);
            commands.Version(Version, (RedisValue)snapshot[0], changed: true);
            await PrepareWrites(store, writes, (string[])snapshot[1]!, commands, token).NoSync();
            token.ThrowIfCancellationRequested();
            if ((long)await commands.Execute(store).NoSync() == 1) return true;
        }
    }

    public async ValueTask<string> AddItem(string id, string document, CancellationToken cancellationToken = default)
    {
        if (!await Mutate("add", id, document, cancellationToken).NoSync()) throw new InvalidOperationException($"Document '{id}' already exists.");
        return document;
    }

    public async ValueTask<string?> UpdateItem(string id, string document, CancellationToken cancellationToken = default) =>
        await Mutate("update", id, document, cancellationToken).NoSync() ? document : null;

    public async ValueTask<string> UpdateItemStrict(string id, string document, CancellationToken cancellationToken = default) =>
        await UpdateItem(id, document, cancellationToken).NoSync() ?? throw new KeyNotFoundException($"Document '{id}' does not exist.");

    public async ValueTask DeleteItem(string id, CancellationToken cancellationToken = default) =>
        _ = await Mutate("delete", id, null, cancellationToken).NoSync();

    public async ValueTask<string?> GetItem(string id, CancellationToken cancellationToken = default)
    {
        IDatabase store = await Store(cancellationToken).NoSync();
        RedisValue value = await store.HashGetAsync(Document(Id(id)), "json").WaitAsync(cancellationToken).NoSync();
        return value.IsNull ? null : value.ToString();
    }

    public async ValueTask<string> GetItemStrict(string id, CancellationToken cancellationToken = default) =>
        await GetItem(id, cancellationToken).NoSync() ?? throw new KeyNotFoundException($"Document '{id}' does not exist.");

    public async ValueTask<List<string>> GetAllItems(CancellationToken cancellationToken = default)
    {
        IDatabase store = await Store(cancellationToken).NoSync();
        RedisValue[] values = await ReadSetFields(store, Ids, ["json"], cancellationToken).NoSync();
        return values.Select(value => value.ToString()).ToList();
    }

    public async ValueTask<List<string>> GetAllIds(CancellationToken cancellationToken = default)
    {
        IDatabase store = await Store(cancellationToken).NoSync();
        RedisValue[] values = await ReadSetFields(store, Ids, ["id"], cancellationToken).NoSync();
        return values.Select(value => value.ToString()).ToList();
    }

    public async ValueTask<List<IdValuePair>> GetLibrarianItems(CancellationToken cancellationToken = default)
    {
        IDatabase store = await Store(cancellationToken).NoSync();
        RedisValue[] values = await ReadSetFields(store, Ids, ["id", "json"], cancellationToken).NoSync();
        var items = new List<IdValuePair>(values.Length / 2);
        for (var i = 0; i < values.Length; i += 2) items.Add(new IdValuePair { Id = values[i].ToString(), Value = values[i + 1].ToString() });
        return items;
    }

    private const string ClearSnapshotScript = """
        return {redis.call('GET', KEYS[1]), redis.call('SMEMBERS', KEYS[2]), redis.call('SMEMBERS', KEYS[3])}
        """;

    // A sorted index already contains every bucket value. Skip past the entire
    // last bucket of each page, even when millions of IDs share that value.
    private const string ReadBucketValuesScript = """
        local lower, values = ARGV[1], {}
        for page = 1, 16 do
            local members = redis.call('ZRANGEBYLEX', KEYS[1], lower, '+', 'LIMIT', 0, 128)
            local last
            for _, member in ipairs(members) do
                local value = string.sub(member, 1, string.find(member, '!', 1, true)-1)
                if value ~= last then values[#values+1] = value; last = value end
            end
            if #members < 128 then return {false, values} end
            lower = '(' .. last .. '!~'
        end
        return {lower, values}
        """;

    public async ValueTask DeleteAllItems(CancellationToken cancellationToken = default)
    {
        IDatabase store = await Store(cancellationToken).NoSync();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = (RedisResult[])(await store.ScriptEvaluateAsync(ClearSnapshotScript, [Version, Schema, Ids])
                .WaitAsync(cancellationToken).NoSync())!;
            RedisValue version = (RedisValue)snapshot[0];
            var keys = new List<RedisKey> { Ids };
            foreach (string id in (string[])snapshot[2]!) keys.Add(Document(id));
            foreach (string path in (string[])snapshot[1]!)
            {
                RedisKey index = Index(path);
                keys.Add(index);
                keys.Add(Present(path));
                if (!_database.UseCompactStorage)
                {
                    RedisKey distinct = Distinct(path);
                    keys.Add(distinct);
                    foreach (RedisValue value in await store.SortedSetRangeByRankAsync(distinct).NoSync())
                        keys.Add(Bucket(path, value.ToString()));
                    continue;
                }
                string? lower = "-";
                do
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var page = (RedisResult[])(await store.ScriptEvaluateAsync(ReadBucketValuesScript, [index], [lower])
                        .WaitAsync(cancellationToken).NoSync())!;
                    foreach (string value in (string[])page[1]!) keys.Add(Bucket(path, value));
                    lower = (string?)page[0];
                } while (lower is not null);
            }
            cancellationToken.ThrowIfCancellationRequested();
            ITransaction transaction = Transaction(store, version);
            var commands = new List<Task> { transaction.KeyDeleteAsync(keys.ToArray()), ChangeVersion(transaction) };
            if (await Commit(transaction, commands).NoSync()) return;
        }
    }

    // Declare an empty compact index in one operation, before writers start. A
    // populated container still needs the full, version-checked backfill below.
    private const string DeclareCompactIndex = """
        if redis.call('SISMEMBER', KEYS[1], ARGV[1]) == 1 then return 1 end
        if redis.call('SCARD', KEYS[2]) ~= 0 then return 0 end
        redis.call('SADD', KEYS[3], ARGV[1])
        redis.call('SADD', KEYS[1], ARGV[1])
        redis.call('SET', KEYS[4], ARGV[2])
        return 1
        """;

    public async ValueTask EnsureIndex(string fieldPath, CancellationToken cancellationToken = default)
    {
        RedisIndexValue.ValidatePath(fieldPath);
        IDatabase store = await Store(cancellationToken).NoSync();
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attempt == 0 && _database.UseCompactStorage && _lastBatchSchema is null)
            {
                if ((long)await store.ScriptEvaluateAsync(DeclareCompactIndex, [Schema, Ids, SortSchema, Version],
                        [fieldPath, Guid.NewGuid().ToString("N")]).WaitAsync(cancellationToken).NoSync() == 1) return;
            }
            else if (await store.SetContainsAsync(Schema, fieldPath).WaitAsync(cancellationToken).NoSync()) return;
            RedisValue version = await store.StringGetAsync(Version).WaitAsync(cancellationToken).NoSync();
            RedisValue[] documents = await ReadSetFields(store, Ids, ["#", "json"], cancellationToken).NoSync();
            var entries = new List<(string Id, string Value)>();
            for (var i = 0; i < documents.Length; i += 2)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using JsonDocument json = JsonDocument.Parse(documents[i + 1].ToString());
                string? value = RedisIndexValue.Read(json.RootElement, fieldPath);
                if (value is not null) entries.Add((documents[i].ToString(), value));
            }
            cancellationToken.ThrowIfCancellationRequested();
            ITransaction transaction = Transaction(store, version);
            var commands = new List<Task>();
            foreach ((string Id, string Value) entry in entries)
            {
                commands.Add(transaction.HashSetAsync(Document(entry.Id), Field(fieldPath), entry.Value));
                commands.Add(transaction.HashSetAsync(Document(entry.Id), SortField(fieldPath), entry.Value + "!" + entry.Id));
                commands.Add(transaction.SortedSetAddAsync(Index(fieldPath), entry.Value + "!" + entry.Id, 0));
                if (!_database.UseCompactStorage) commands.Add(transaction.SortedSetAddAsync(Distinct(fieldPath), entry.Value, 0));
                commands.Add(transaction.SetAddAsync(Bucket(fieldPath, entry.Value), entry.Id));
                commands.Add(transaction.SetAddAsync(Present(fieldPath), entry.Id));
            }
            commands.Add(transaction.SetAddAsync(Schema, fieldPath));
            commands.Add(transaction.SetAddAsync(SortSchema, fieldPath));
            commands.Add(ChangeVersion(transaction));
            if (await Commit(transaction, commands).NoSync()) return;
            await RetryIndexConflict(attempt, cancellationToken).NoSync();
        }
    }

    private static async ValueTask RetryIndexConflict(int attempt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (attempt >= 7) throw new TimeoutException("The Librarian index repeatedly changed during the operation.");
        await Task.Delay(Random.Shared.Next(1, 10), token).NoSync();
    }

    private async ValueTask<LibrarianQueryResult<T>> Indexed<T>(string path, string min, string max, bool descending, int skip, int take, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        IDatabase store = await Store(token).NoSync();
        RedisIndexValue.ValidatePath(path);
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            RedisResult snapshot = await store.ScriptEvaluateAsync(IndexRangeScript, [Schema, Version, Index(path)],
                [path, descending ? "ZREVRANGEBYLEX" : "ZRANGEBYLEX", descending ? max : min, descending ? min : max, skip, take]).WaitAsync(token).NoSync();
            if (snapshot.IsNull) throw new InvalidOperationException($"Index '{path}' does not exist.");
            var parts = (RedisResult[])snapshot!;
            var version = (RedisValue)parts[0];
            var members = (RedisResult[])parts[1]!;
            var documents = new RedisValue[members.Length];
            var conflict = false;
            // Bound in-flight commands and observe cancellation between windows, including large backlogs.
            for (var start = 0; start < members.Length; start += 128)
            {
                token.ThrowIfCancellationRequested();
                int length = Math.Min(128, members.Length - start);
                var keys = new RedisKey[length + 1];
                keys[0] = Version;
                for (var i = 0; i < length; i++)
                {
                    var member = members[start + i].ToString();
                    keys[i + 1] = Document(member[(member.IndexOf('!') + 1)..]);
                }
                RedisResult read = await store.ScriptEvaluateAsync(ReadIndexedItemsScript, keys,
                    [version.IsNull ? "0" : "1", version.IsNull ? "" : version]).WaitAsync(token).NoSync();
                if (read.IsNull) { conflict = true; break; }
                var values = (RedisResult[])read!;
                for (var i = 0; i < values.Length; i++) documents[start + i] = (RedisValue)values[i];
            }
            if (conflict)
            {
                await RetryIndexConflict(attempt, token).NoSync();
                continue;
            }
            var items = new List<T>(documents.Length);
            foreach (RedisValue document in documents)
            {
                token.ThrowIfCancellationRequested();
                items.Add(LibrarianJson.Deserialize<T>(document.ToString())!);
            }
            return new LibrarianQueryResult<T> { Items = items, Index = path, IndexEntriesExamined = members.Length, DocumentsDeserialized = documents.Length };
        }
    }

    public ValueTask<LibrarianQueryResult<T>> FindByIndex<T>(string fieldPath, object? value, int skip = 0, int take = 100, CancellationToken cancellationToken = default)
    {
        string encoded = RedisIndexValue.Encode(value);
        return Indexed<T>(fieldPath, "[" + encoded + "!", "[" + encoded + "!~", false, skip, take, cancellationToken);
    }

    public async ValueTask<int> CountByIndex(string fieldPath, object? value, CancellationToken cancellationToken = default)
    {
        string encoded = RedisIndexValue.Encode(value);
        return await CountIndex(fieldPath, "[" + encoded + "!", "[" + encoded + "!~", cancellationToken).NoSync();
    }

    public async ValueTask<bool> ExistsByIndex(string fieldPath, object? value, CancellationToken cancellationToken = default) =>
        await CountByIndex(fieldPath, value, cancellationToken).NoSync() != 0;

    public ValueTask<LibrarianQueryResult<T>> FindRangeByIndex<T>(string fieldPath, object? minimum = null, object? maximum = null,
        bool descending = false, int skip = 0, int take = 100, CancellationToken cancellationToken = default)
    {
        string? min = minimum is null ? null : RedisIndexValue.Encode(minimum);
        string? max = maximum is null ? null : RedisIndexValue.Encode(maximum);
        if (min is not null && max is not null && min[0] != max[0]) throw new ArgumentException("Range bounds must have the same scalar type.");
        return Indexed<T>(fieldPath, min is null ? "-" : "[" + min + "!", max is null ? "+" : "[" + max + "!~", descending, skip, take, cancellationToken);
    }

    public IQueryable<T> BuildQueryable<T>()
    {
        _ = LibrarianJson.Contract(typeof(T));
        ObjectDisposedException.ThrowIf(_disposed.Value, this);
        return (IQueryable<T>)_queryRoots.GetOrAdd(typeof(T), static (_, container) =>
            new LibrarianQueryable<T>(new RedisQueryProvider<T>(container)), this);
    }

    internal async ValueTask<RedisResult> ExecuteQuery(RedisQueryPlan plan, CancellationToken cancellationToken = default)
    {
        IDatabase store = await Store(cancellationToken).NoSync();
        await EnsureQueryIndexes(store, plan, cancellationToken).NoSync();
        if (!plan.CountOnly && plan.Order is not null && (long)plan.Skip + plan.Take <= 16)
        {
            RedisResult? page = await TryOrderedHead(store, plan, cancellationToken).NoSync();
            if (page is not null) return page;
        }
        if (plan.CountOnly && plan.Order is null && TryDirectSet(plan.Filter, out RedisKey direct))
        {
            long count = await store.SetLengthAsync(direct).WaitAsync(cancellationToken).NoSync();
            return RedisResult.Create(Math.Min(plan.Take, Math.Max(0, count - plan.Skip)));
        }
        for (var attempt = 0; ; attempt++)
        {
            var commands = new RedisQueryCommands(_prefix);
            RedisKey matches = Evaluate(plan.Filter, commands);
            if (plan.Order is not null)
                matches = commands.Combine("SINTERSTORE", [matches, Present(plan.Order)]);
            RedisResult result = await commands.Execute(store, matches, plan, Version,
                plan.Order is null ? default : Index(plan.Order)).WaitAsync(cancellationToken).NoSync();
            if (plan.CountOnly) return result;
            var snapshot = (RedisResult[])result!;
            var version = (RedisValue)snapshot[0];
            var ids = (string[])snapshot[2]!;
            if ((long)snapshot[1] == 1)
            {
                // Sparse matches: read only sort fields, rather than scanning the entire ordered index.
                RedisValue[]? sortValues = await ReadFields(store, version, ids, [SortField(plan.Order!)], cancellationToken).NoSync();
                if (sortValues is null) { await RetryIndexConflict(attempt, cancellationToken).NoSync(); continue; }
                var order = Enumerable.Range(0, ids.Length);
                ids = (plan.Descending
                    ? order.OrderByDescending(i => sortValues[i].ToString(), StringComparer.Ordinal)
                    : order.OrderBy(i => sortValues[i].ToString(), StringComparer.Ordinal))
                    .Skip(plan.Skip).Take(plan.Take).Select(i => ids[i]).ToArray();
            }
            RedisValue[]? documents = await ReadFields(store, version, ids, ["json"], cancellationToken).NoSync();
            if (documents is not null) return RedisResult.Create(documents);
            await RetryIndexConflict(attempt, cancellationToken).NoSync();
        }
    }

    private bool TryDirectSet(RedisQueryFilter filter, out RedisKey key)
    {
        if (filter.Operation == "all") { key = Ids; return true; }
        if (filter.Operation == "term" && filter.Minimum[0] == '[' && filter.Maximum.Length == filter.Minimum.Length + 1
            && filter.Maximum[^1] == '~' && filter.Maximum.AsSpan(0, filter.Minimum.Length).SequenceEqual(filter.Minimum))
        {
            key = Bucket(filter.Path!, filter.Minimum[1..^1]);
            return true;
        }
        key = default;
        return false;
    }

    private RedisKey Evaluate(RedisQueryFilter filter, RedisQueryCommands commands)
    {
        if (filter.Operation == "none") return commands.Empty();
        if (filter.Operation == "in") return commands.Combine("SUNIONSTORE",
            filter.Values!.Select(value => Bucket(filter.Path!, value)).ToArray());
        if (TryDirectSet(filter, out RedisKey direct)) return direct;
        if (filter.Operation == "term") return commands.Range(Index(filter.Path!), filter.Minimum, filter.Maximum);
        RedisKey left = Evaluate(filter.Left!, commands);
        if (filter.Operation == "not") return commands.Combine("SDIFFSTORE", [Ids, left]);
        RedisKey right = Evaluate(filter.Right!, commands);
        return commands.Combine(filter.Operation == "and" ? "SINTERSTORE" : "SUNIONSTORE", [left, right]);
    }

    public void Dispose()
    {
        if (!_disposed.TrySetTrue()) return;
        _queryRoots.Clear();
    }
}
