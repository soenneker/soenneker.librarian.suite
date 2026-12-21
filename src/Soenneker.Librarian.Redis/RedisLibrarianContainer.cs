using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Soenneker.Utils.Json;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Atomics.ValueBools;
using Soenneker.Asyncs.Semaphores;
using Soenneker.Dtos.IdValuePair;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Librarian.Abstractions;
using Soenneker.Librarian.Abstractions.Queries;
using Soenneker.Librarian.Abstractions.Serialization;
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
        string segment = RedisIndexValue.KeySegment(path);
        return value is null ? string.Concat(_prefix, kind, segment) : $"{_prefix}{kind}{segment}:{value}";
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

    // The cached schema is only a proposal. Check it and the live index fields in
    // the same script as the write. A changed index needs the regular delta commit.
    private const string MutationSnapshotScript = """
        local mode, doc = ARGV[1], KEYS[3]
        local exists = redis.call('HEXISTS', doc, 'json') == 1
        if ARGV[7] and ARGV[7] ~= '' and (not exists or redis.call('HGET', doc, 'revision') ~= ARGV[7]) then return 0 end
        if (mode == 'add' and exists) or (mode == 'update' and not exists) then return 0 end
        if mode == 'delete' and not exists then return 1 end
        local paths = redis.call('SMEMBERS', KEYS[2])
        local direct = #paths == 0 and #ARGV >= 7
        if #paths > 0 and #ARGV == 7 + 3 * #paths then
            local fields = {}
            for i, path in ipairs(paths) do
                local p = 8 + 3 * (i-1)
                if path ~= ARGV[p] then break end
                fields[i] = ARGV[p+1]
            end
            if #fields == #paths then
                fields[#paths+1] = 'id'
                local row = redis.call('HMGET', doc, unpack(fields))
                direct = mode == 'update'
                for i = 1, #paths do
                    if (row[i] or '') ~= ARGV[10 + 3 * (i-1)] then direct = false; break end
                end
                -- The commit rechecks the row and these exact paths. No container
                -- version or schema needs to travel back for a complete row.
                if not direct and row[#paths+1] then
                    row[#paths+1] = 1
                    return {false, false, {row}}
                end
            end
        end
        if direct then
            if ARGV[6] == '' then redis.call('INCR', KEYS[1])
            else redis.call('SET', KEYS[1], ARGV[6]) end
            if mode == 'delete' then
                redis.call('DEL', doc)
                redis.call('SREM', KEYS[4], ARGV[2])
            else
                local added = redis.call('HSET', doc, 'json', ARGV[4], 'revision', ARGV[5])
                if added > 0 and redis.call('HSETNX', doc, 'id', ARGV[3]) == 1 then
                    redis.call('SADD', KEYS[4], ARGV[2])
                end
            end
            return 1
        end
        local version = redis.call('GET', KEYS[1])
        if #paths == 0 or #paths > 128 then return {version, paths} end
        local fields = {}
        for i, path in ipairs(paths) do
            if string.find(path, '[^A-Za-z0-9._%-]') then return {version, paths} end
            fields[i] = 'index:' .. path
        end
        fields[#paths+1] = 'id'
        local row = redis.call('HMGET', doc, unpack(fields))
        row[#paths+1] = row[#paths+1] and 1 or 0
        return {version, paths, {row}}
        """;

    private RedisValue[] MutationArguments(string mode, string normalized, string id, string? document, string? expected, string? next,
        RedisBatchIndex[]? schema)
    {
        // Indexed inserts need a delta commit. Avoid uploading the document twice.
        if (mode == "add" && schema is { Length: > 0 }) return [mode];
        var args = new RedisValue[7 + 3 * (schema?.Length ?? 0)];
        args[0] = mode;
        args[1] = normalized;
        args[2] = id;
        args[3] = document ?? "";
        args[4] = document is null ? "" : next ?? Guid.NewGuid().ToString();
        args[5] = _database.UseCompactStorage ? Guid.NewGuid().ToString("N") : "";
        args[6] = expected ?? "";
        // Each proposed index adds its path, escaped hash field and encoded value.
        if (schema is not { Length: > 0 }) return args;
        try
        {
            using JsonDocument? json = document is null ? null : JsonDocument.Parse(document);
            int i = 7;
            foreach (RedisBatchIndex index in schema)
            {
                args[i++] = index.Path;
                args[i++] = index.Field;
                args[i++] = json is null ? "" : RedisIndexValue.Read(json.RootElement, index.Path) ?? "";
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            // Check existence before rejecting invalid indexed values for a missing row.
            return args[..7];
        }
        return args;
    }

    // A local queue exists only while writers contend for this ID. Redis still
    // validates the previous fields and schema in case a remote writer intervenes.
    private Dictionary<string, RedisMutationQueue>? _queues;
    private volatile bool _hasQueuedWriters;

    private RedisMutationQueue? JoinQueue(string id, bool create)
    {
        if (!create && !_hasQueuedWriters) return null;
        var queues = LazyInitializer.EnsureInitialized(ref _queues);
        lock (queues)
        {
            if (!queues.TryGetValue(id, out var queue))
            {
                if (!create) return null;
                queues.Add(id, queue = new RedisMutationQueue());
                _hasQueuedWriters = true;
            }
            queue.Users++;
            return queue;
        }
    }

    private void LeaveQueue(string id, RedisMutationQueue queue)
    {
        var queues = _queues!;
        lock (queues)
        {
            if (--queue.Users == 0) queues.Remove(id);
            _hasQueuedWriters = queues.Count != 0;
        }
    }

    private static bool MatchesUpdate(RedisValue[] prior, RedisValue[] args)
    {
        if (prior.Length != args.Length || prior[1] != args[1]) return false;
        for (int i = 7; i < args.Length; i += 3)
            if (prior[i] != args[i]) return false;
        return true;
    }

    private async ValueTask<bool> Mutate(string mode, string id, string? document, CancellationToken token,
        string? expected = null, string? next = null)
    {
        string normalized = Id(id);
        if (mode != "delete") ArgumentNullException.ThrowIfNull(document);
        IDatabase store = await Store(token).NoSync();
        if (mode == "add" && _lastBatchSchema is { Length: > 0 } schema &&
            PrepareIndexedInsert(schema, id, normalized, document!) is { } insert)
        {
            token.ThrowIfCancellationRequested();
            long result = (long)await ExecuteMutation(store, insert).NoSync();
            if (result == 1) return true;
            if (result == -1) return false;
            // Changed schema or partial hash. Reconcile against a fresh snapshot.
        }
        RedisKey[] keys = [Version, Schema, Document(normalized), Ids];
        RedisBatchIndex[]? proposed = _lastBatchSchema;
        RedisValue[] args = MutationArguments(mode, normalized, id, document, expected, next, proposed);
        bool eligible = mode == "update" && args.Length > 7 && expected is null;
        RedisMutationQueue? queue = null;
        SemaphoreLease lease = default;
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                if (eligible && queue is null && (queue = JoinQueue(normalized, create: attempt != 0)) is not null)
                {
                    lease = await queue.Gate.Acquire(token).NoSync();
                    // A confirmed predecessor can replace the snapshot read. On any mismatch
                    // take a fresh snapshot while holding the local permit.
                    RedisValue[]? prior = queue.Previous;
                    queue.Previous = null;
                    if (prior is not null && MatchesUpdate(prior, args))
                    {
                        RedisBatchCommands guarded = TakeMutationCommands();
                        TryPrepareMutation(guarded, keys[2], normalized, id, document, expected, proposed!, null, args, true, prior);
                        token.ThrowIfCancellationRequested();
                        if ((long)await ExecuteMutation(store, guarded).NoSync() == 1)
                        {
                            queue.Previous = args;
                            return true;
                        }
                    }
                    token.ThrowIfCancellationRequested();
                }
                // The script may commit. Always observe its outcome after submission.
                RedisResult result = await store.ScriptEvaluateAsync(MutationSnapshotScript, keys, args).NoSync();
                if (result.Resp2Type == ResultType.Integer)
                {
                    bool committed = (int)result == 1;
                    if (queue is not null && committed) queue.Previous = args;
                    return committed;
                }
                var snapshot = (RedisResult[])result!;
                bool matched = snapshot[1].IsNull;
                string[] paths = matched ? [] : (string[])snapshot[1]!;
                RedisBatchIndex[]? indexes = matched ? proposed : RememberSchema(paths);
                var rows = snapshot.Length == 3 ? (RedisResult[])snapshot[2]! : null;
                RedisBatchCommands commands = TakeMutationCommands();
                if (mode == "add" || indexes is null || rows is null ||
                    !TryPrepareMutation(commands, keys[2], normalized, id, document, expected, indexes, (RedisResult[])rows[0]!, args, matched))
                {
                    commands.Version(Version, (RedisValue)snapshot[0], changed: true);
                    await PrepareWrites(store, [new Abstractions.Transactions.LibrarianWrite("unused", id, document)], paths,
                        commands, token, args.Length == 1 ? null : (string?)args[4], rows).NoSync();
                }
                token.ThrowIfCancellationRequested();
                long outcome = (long)await ExecuteMutation(store, commands).NoSync();
                if (outcome == 1)
                {
                    if (queue is not null && matched) queue.Previous = args;
                    return true;
                }
                if (outcome == -1) return false;
            }
        }
        finally
        {
            if (queue is not null)
            {
                lease.Dispose();
                LeaveQueue(normalized, queue);
            }
        }
    }

    public async ValueTask<string> AddItem(string id, string document, CancellationToken cancellationToken = default)
    {
        if (!await TryAdd(id, document, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException($"Document '{id}' already exists.");
        return document;
    }

    public ValueTask<bool> TryAdd(string id, string document, CancellationToken cancellationToken = default) =>
        Mutate("add", id, document, cancellationToken);

    public async ValueTask<string?> UpdateItem(string id, string document, CancellationToken cancellationToken = default) =>
        await Mutate("update", id, document, cancellationToken).NoSync() ? document : null;

    public async ValueTask<string> UpdateItemStrict(string id, string document, CancellationToken cancellationToken = default) =>
        await Mutate("update", id, document, cancellationToken).NoSync() ? document : throw new KeyNotFoundException($"Document '{id}' does not exist.");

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
        var (_, _, values) = await ReadSetFields(store, Ids, JsonFields, cancellationToken).NoSync();
        var items = new List<string>(values.Length);
        foreach (RedisResult value in values) items.Add(((RedisValue)value).ToString());
        return items;
    }

    public async ValueTask<List<string>> GetAllIds(CancellationToken cancellationToken = default)
    {
        IDatabase store = await Store(cancellationToken).NoSync();
        var (_, _, values) = await ReadSetFields(store, Ids, ["id"], cancellationToken).NoSync();
        var items = new List<string>(values.Length);
        foreach (RedisResult value in values) items.Add(((RedisValue)value).ToString());
        return items;
    }

    public async ValueTask<List<IdValuePair>> GetLibrarianItems(CancellationToken cancellationToken = default)
    {
        IDatabase store = await Store(cancellationToken).NoSync();
        var (_, _, values) = await ReadSetFields(store, Ids, ["id", "json"], cancellationToken).NoSync();
        var items = new List<IdValuePair>(values.Length / 2);
        for (var i = 0; i < values.Length; i += 2) items.Add(new IdValuePair { Id = ((RedisValue)values[i]).ToString(), Value = ((RedisValue)values[i + 1]).ToString() });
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

    private const string DeclareEmptyIndex = """
        if redis.call('SISMEMBER', KEYS[1], ARGV[1]) == 1 then return 1 end
        if redis.call('SCARD', KEYS[2]) ~= 0 then return 0 end
        if ARGV[2] == '' then redis.call('INCR', KEYS[4])
        else redis.call('SET', KEYS[4], ARGV[2]) end
        redis.call('SADD', KEYS[3], ARGV[1])
        redis.call('SADD', KEYS[1], ARGV[1])
        return 1
        """;

    // Limit the size of each script request. Every document and bucket key is
    // explicit for cluster routing. The transaction publishes all chunks together.
    private const int BackfillChunkSize = 32;
    private const string BackfillIndexScript = """
        local distinct = KEYS[3] ~= KEYS[1]
        for p = 3, #ARGV, 2 do
            local id, value = ARGV[p], ARGV[p+1]
            local member = value .. "!" .. id
            redis.call("HSET", KEYS[p+1], ARGV[1], value, ARGV[2], member)
            redis.call("ZADD", KEYS[1], 0, member)
            redis.call("SADD", KEYS[2], id)
            if distinct then redis.call("ZADD", KEYS[3], 0, value) end
            redis.call("SADD", KEYS[p+2], id)
        end
        return 1
        """;

    public async ValueTask EnsureIndex(string fieldPath, CancellationToken cancellationToken = default)
    {
        RedisIndexValue.ValidatePath(fieldPath);
        IDatabase store = await Store(cancellationToken).NoSync();
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_lastBatchSchema is { Length: > 0 })
            {
                if (await store.SetContainsAsync(Schema, fieldPath).WaitAsync(cancellationToken).NoSync()) return;
            }
            else if ((long)await store.ScriptEvaluateAsync(DeclareEmptyIndex, [Schema, Ids, SortSchema, Version],
                         [fieldPath, _database.UseCompactStorage ? Guid.NewGuid().ToString("N") : ""]).WaitAsync(cancellationToken).NoSync() == 1)
                return;
            var (version, ids, documents) = await ReadSetFields(store, Ids, JsonFields, cancellationToken, window: 64).NoSync();
            var entries = new List<(string Id, string Value)>();
            for (var i = 0; i < documents.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using JsonDocument json = JsonDocument.Parse((byte[])documents[i]!);
                string? value = RedisIndexValue.Read(json.RootElement, fieldPath);
                if (value is not null) entries.Add((ids[i], value));
            }
            cancellationToken.ThrowIfCancellationRequested();
            var index = new RedisBatchIndex(_prefix, fieldPath, _database.UseCompactStorage);
            ITransaction transaction = Transaction(store, version);
            var commands = new List<Task>(entries.Count / BackfillChunkSize + 4);
            for (int start = 0; start < entries.Count; start += BackfillChunkSize)
                commands.Add(BackfillChunk(transaction, index, entries, start));
            commands.Add(transaction.SetAddAsync(Schema, fieldPath));
            commands.Add(transaction.SetAddAsync(SortSchema, fieldPath));
            commands.Add(ChangeVersion(transaction));
            if (await Commit(transaction, commands).NoSync()) return;
            await RetryIndexConflict(attempt, cancellationToken).NoSync();
        }
    }

    private Task<RedisResult> BackfillChunk(ITransaction transaction, RedisBatchIndex index,
        List<(string Id, string Value)> entries, int start)
    {
        int count = Math.Min(BackfillChunkSize, entries.Count - start);
        var keys = new RedisKey[3 + 2 * count];
        keys[0] = index.Index;
        keys[1] = index.Present;
        keys[2] = _database.UseCompactStorage ? index.Index : index.Distinct;
        var args = new RedisValue[2 + 2 * count];
        args[0] = index.Field;
        args[1] = index.SortField;
        for (int i = 0; i < count; i++)
        {
            var (id, value) = entries[start + i];
            int p = 2 + 2 * i;
            keys[p + 1] = Document(id);
            keys[p + 2] = index.Bucket(value);
            args[p] = id;
            args[p + 1] = value;
        }
        // MULTI cannot recover a script cache miss after EXEC.
        return transaction.ScriptEvaluateAsync(BackfillIndexScript, keys, args, CommandFlags.NoScriptCache);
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
                    keys[i + 1] = string.Concat(_prefix, "document:", member.AsSpan(member.IndexOf('!') + 1));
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
            if (documents.Length != 0)
            {
                token.ThrowIfCancellationRequested();
                var contract = (JsonTypeInfo<T>)LibrarianJson.Contract(typeof(T));
                foreach (RedisValue document in documents)
                {
                    token.ThrowIfCancellationRequested();
                    items.Add(JsonUtil.Deserialize(((byte[]?)document).AsSpan(), contract)!);
                }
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
        if (plan.Order is null && plan.Filter is { Operation: "term" } term &&
            (plan.CountOnly || IsEquality(term)))
            return await ExecuteTerm(store, plan, term, cancellationToken).NoSync();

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
                var sortValues = (RedisResult[]?)await ReadFields(store, version, ids, [SortField(plan.Order!)], cancellationToken).NoSync();
                if (sortValues is null) { await RetryIndexConflict(attempt, cancellationToken).NoSync(); continue; }
                var order = Enumerable.Range(0, ids.Length);
                ids = (plan.Descending
                    ? order.OrderByDescending(i => ((RedisValue)sortValues[i]).ToString(), StringComparer.Ordinal)
                    : order.OrderBy(i => ((RedisValue)sortValues[i]).ToString(), StringComparer.Ordinal))
                    .Skip(plan.Skip).Take(plan.Take).Select(i => ids[i]).ToArray();
            }
            RedisResult? documents = await ReadQueryDocuments(store, version, ids, cancellationToken).NoSync();
            if (documents is not null) return documents;
            await RetryIndexConflict(attempt, cancellationToken).NoSync();
        }
    }

    private bool TryDirectSet(RedisQueryFilter filter, out RedisKey key)
    {
        if (filter.Operation == "all") { key = Ids; return true; }
        if (IsEquality(filter))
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
        if (filter.Operation == "in")
        {
            string[] values = filter.Values!;
            var keys = new RedisKey[values.Length];
            for (int i = 0; i < keys.Length; i++)
                keys[i] = Bucket(filter.Path!, values[i]);
            return commands.Combine("SUNIONSTORE", keys);
        }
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
