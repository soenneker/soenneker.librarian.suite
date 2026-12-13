using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Librarian.Abstractions;
using Soenneker.Librarian.Redis;
using Soenneker.Librarian.Abstractions.Transactions;
using StackExchange.Redis;

namespace Soenneker.Librarian.Suite.Tests;

[NotInParallel("Redis")]
public class RedisContentionTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Competing_index_changes_keep_one_winner_and_remove_old_buckets(bool compact, CancellationToken ct)
    {
        await using var fixture = new RedisPersistenceFixture();
        IDatabase store = await fixture.GetStore();
        await using var database = new RedisLibrarianDatabase(fixture.Key, _ => ValueTask.FromResult(store), fixture.KeyPrefix)
            { UseCompactStorage = compact };
        var rows = await database.GetContainer("indexed", ct);
        await rows.EnsureIndex("rank", ct);
        await rows.EnsureIndex("na:me", ct);
        await rows.AddItem("row", """{"rank":0,"na:me":0}""", ct);
        var original = (await rows.GetItemWithVersion("row", ct))!;
        const int count = 16;
        async Task<bool> Attempt(int rank)
        {
            string json = $$"""{"rank":{{rank}},"na:me":{{rank}}}""";
            return await rows.UpdateItemIfVersion("row", json, original.Version, ct) is not null;
        }
        var attempts = new Task<bool>[count];
        for (int i = 0; i < count; i++) attempts[i] = Attempt(i + 1);
        if (Array.FindAll(await Task.WhenAll(attempts), won => won).Length != 1)
            throw new Exception("Competing revisions did not produce exactly one winner.");

        var writes = new Task<string>[count];
        for (int i = 0; i < count; i++)
            writes[i] = rows.UpdateItemStrict("row", $$"""{"rank":{{i}}}""", ct).AsTask();
        await Task.WhenAll(writes);
        await rows.DeleteItem("row", ct);
        for (int i = 0; i <= count; i++)
            if (await rows.CountByIndex("rank", i, ct) != 0 || await rows.CountByIndex("na:me", i, ct) != 0)
                throw new Exception("An obsolete bucket survived competing index changes.");
    }

    [Test]
    public async Task Shared_row_writers_reconcile_remote_changes_and_cancellation(CancellationToken ct)
    {
        await using var fixture = new RedisPersistenceFixture();
        await using var peer = fixture.CreateDatabase();
        var local = await fixture.Database.GetContainer("shared", ct);
        var remote = await peer.GetContainer("shared", ct);
        await local.EnsureIndex("rank", ct);
        await local.AddItem("row", """{"rank":0}""", ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task Write(int writer)
        {
            var rows = writer % 2 == 0 ? local : remote;
            var token = writer % 3 == 0 ? stop.Token : ct;
            try
            {
                for (int i = 0; i < 12; i++)
                    await rows.UpdateItemStrict("ROW", $$"""{"rank":{{writer}},"other":{{writer}}}""", token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested && !ct.IsCancellationRequested) { }
        }
        await remote.EnsureIndex("other", ct);
        var writers = new Task[16];
        for (int i = 0; i < writers.Length; i++) writers[i] = Write(i);
        await Task.WhenAny(writers);
        stop.Cancel();
        await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(20), ct);
        await local.UpdateItemStrict("row", """{"rank":42,"other":42}""", ct);
        foreach (string path in new[] { "rank", "other" })
        {
            if (await remote.CountByIndex(path, 42, ct) != 1) throw new Exception("Final update was lost.");
            for (int i = 0; i < writers.Length; i++)
                if (await remote.CountByIndex(path, i, ct) != 0) throw new Exception("A stale bucket survived.");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Backfill_spans_chunks_and_preserves_sparse_rows_and_escaped_ids(bool compact, CancellationToken ct)
    {
        await using var fixture = new RedisPersistenceFixture();
        IDatabase store = await fixture.GetStore();
        await using var database = new RedisLibrarianDatabase(fixture.Key, _ => ValueTask.FromResult(store), fixture.KeyPrefix)
            { UseCompactStorage = compact };
        var rows = await database.GetContainer("bulk", ct);
        var writes = new LibrarianWrite[259];
        for (int i = 0; i < writes.Length; i++)
            writes[i] = new("bulk", $"Row:{i:D3}", i % 2 == 0 ? $$"""{"ra:nk":{{i}},"name":"é"}""" : "{}");
        if (!await database.Execute(new(writes), ct)) throw new Exception("Batch failed.");
        await rows.EnsureIndex("ra:nk", ct);
        await rows.EnsureIndex("name", ct);
        if (await rows.CountByIndex("name", "é", ct) != 130 || await rows.CountByIndex("ra:nk", 258, ct) != 1)
            throw new Exception("Index chunk boundary lost a document.");
        var pairs = await rows.GetLibrarianItems(ct);
        if (pairs.Count != writes.Length) throw new Exception("Incomplete snapshot.");
        for (int i = 0; i < writes.Length; i++)
            if (pairs[i].Id != writes[i].Id || pairs[i].Value != writes[i].Value)
                throw new Exception("Snapshot fields were misaligned.");
        await rows.DeleteItem("ROW:258", ct);
        if (await rows.CountByIndex("name", "é", ct) != 129 || await rows.CountByIndex("ra:nk", 258, ct) != 0)
            throw new Exception("Backfilled fields could not be removed.");
    }

    [Test]
    public async Task Compact_indexes_clear_repeated_and_distinct_buckets_across_pages(CancellationToken ct)
    {
        await using var fixture = new RedisPersistenceFixture();
        IDatabase store = await fixture.GetStore();
        await using var database = new RedisLibrarianDatabase(fixture.Key, _ => ValueTask.FromResult(store), fixture.KeyPrefix)
            { UseCompactStorage = true };
        var rows = await database.GetContainer("indexed", ct);
        await rows.EnsureIndex("rank", ct);
        for (int start = 0; start < 2400; start += 100)
        {
            var writes = new LibrarianWrite[100];
            for (int i = 0; i < writes.Length; i++)
            {
                int id = start + i;
                writes[i] = new("indexed", "id!" + id, $$"""{"rank":{{Math.Max(0, id - 200)}}}""");
            }
            if (!await database.Execute(new(writes), ct)) throw new Exception("An unconditional batch failed.");
        }
        if (await rows.CountByIndex("rank", 0, ct) != 201) throw new Exception("Repeated values lost bucket members.");
        await rows.DeleteAllItems(ct);
        string prefix = fixture.RedisPrefix + "indexed:";
        IServer server = store.Multiplexer.GetServer(store.Multiplexer.GetEndPoints()[0]);
        await foreach (var key in server.KeysAsync(store.Database, prefix + "bucket:*"))
            throw new Exception($"Clearing the index left bucket {key}.");
        if (await rows.CountItems(ct) != 0 || await rows.CountByIndex("rank", 2199, ct) != 0)
            throw new Exception("The cleared index retained documents.");
        await rows.AddItem("next", """{"rank":2199}""", ct);
        if (await rows.CountByIndex("rank", 2199, ct) != 1) throw new Exception("The index was not reusable.");
    }

    [Test]
    public async Task Compact_batch_changes_all_versions_only_when_guards_pass(CancellationToken ct)
    {
        await using var fixture = new RedisPersistenceFixture();
        IDatabase store = await fixture.GetStore();
        await using var database = new RedisLibrarianDatabase(fixture.Key, _ => ValueTask.FromResult(store), fixture.KeyPrefix)
            { UseCompactStorage = true };
        var writes = new LibrarianWrite[72];
        var versions = new RedisKey[writes.Length];
        for (int i = 0; i < writes.Length; i++)
        {
            writes[i] = new("group" + i, "row", "{}");
            versions[i] = fixture.RedisPrefix + "group" + i + ":version";
        }
        var batch = new LibrarianBatch(writes);
        if (!await database.Execute(batch, ct)) throw new Exception("Initial batch failed.");
        RedisValue original = await store.StringGetAsync(versions[0]);
        if (original.IsNull || await database.Execute(new(writes, [new("group71", "row", null)]), ct))
            throw new Exception("The last container did not reject the batch.");
        foreach (RedisValue version in await store.StringGetAsync(versions))
            if (version != original) throw new Exception("A failed batch changed a version.");
        if (!await database.Execute(batch, ct)) throw new Exception("The valid retry failed.");
        RedisValue changed = await store.StringGetAsync(versions[0]);
        foreach (RedisValue version in await store.StringGetAsync(versions))
            if (version != changed || version == original) throw new Exception("The commit missed a container version.");
    }

    [Test]
    public async Task Guarded_index_insert_rechecks_absence_and_remote_schema(CancellationToken ct)
    {
        await using var fixture = new RedisPersistenceFixture();
        var rows = await fixture.Database.GetContainer("indexed", ct);
        await rows.EnsureIndex("rank", ct);
        const string value = """{"rank":3,"name":"new"}""";
        LibrarianBatch Insert(string id) => new([new("indexed", id, value)], [new("indexed", id, null)]);
        if (!await fixture.Database.Execute(Insert("seed"), ct)) throw new Exception("Initial insert failed.");
        await using var peer = fixture.CreateDatabase();
        var remote = await peer.GetContainer("indexed", ct);
        await remote.EnsureIndex("name", ct);
        if (!await fixture.Database.Execute(Insert("next"), ct)) throw new Exception("Schema refresh failed.");
        bool[] results = await Task.WhenAll(fixture.Database.Execute(Insert("race"), ct).AsTask(),
            fixture.Database.Execute(Insert("race"), ct).AsTask());
        if (results[0] == results[1] || await rows.CountByIndex("rank", 3, ct) != 3 ||
            await rows.CountByIndex("name", "new", ct) != 3)
            throw new Exception("Concurrent insert lost its guard or index membership.");
    }

    [Test]
    public async Task Failed_preparation_does_not_leak_writes_into_the_next_batch(CancellationToken ct)
    {
        await using var fixture = new RedisPersistenceFixture();
        var db = fixture.Database;
        var pending = await db.GetContainer("pending", ct);
        var indexed = await db.GetContainer("indexed", ct);
        await indexed.EnsureIndex("rank", ct);
        try
        {
            await db.Execute(new([new("pending", "discard", "{}"), new("indexed", "bad", "{")]), ct);
            throw new Exception("Malformed indexed data was accepted.");
        }
        catch (System.Text.Json.JsonException) { }

        if (!await db.Execute(new([new("other", "saved", "{}")]), ct) ||
            await pending.CountItems(ct) != 0 || await indexed.CountItems(ct) != 0 ||
            await (await db.GetContainer("other", ct)).GetItem("saved", ct) != "{}")
            throw new Exception("A failed batch contaminated the next transaction.");
    }

    [Test]
    public async Task Guarded_rows_keep_escaped_index_names_and_original_ids(CancellationToken ct)
    {
        await using var fixture = new RedisPersistenceFixture();
        var rows = await fixture.Database.GetContainer("items", ct);
        const string path = "tag!雪";
        await rows.EnsureIndex(path, ct);
        const string first = """{"tag!雪":"a"}""", second = """{"tag!雪":"b"}""";
        async Task Apply(string id, string? expected, string? value)
        {
            if (!await fixture.Database.Execute(new([new("items", id, value)], [new("items", id, expected)]), ct))
                throw new Exception("Guarded write failed.");
        }

        await Apply("seed", null, first);
        await Apply("MiXeD", null, first);
        await Apply("MIXED", first, second);
        if (await rows.CountByIndex(path, "a", ct) != 1 || await rows.CountByIndex(path, "b", ct) != 1 ||
            !(await rows.GetAllIds(ct)).Contains("MiXeD"))
            throw new Exception("Cached index names changed bucket membership or document identity.");
        await Apply("mixed", second, null);
        if (await rows.CountByIndex(path, "b", ct) != 0) throw new Exception("Deletion left a stale bucket.");
    }

    [Test]
    public async Task Schema_refresh_ignores_peer_writes_but_rechecks_the_target(CancellationToken ct)
    {
        await using var fixture = new RedisPersistenceFixture();
        var rows = await fixture.Database.GetContainer("indexed", ct);
        await rows.EnsureIndex("rank", ct);
        IDatabase wrapped = DispatchProxy.Create<IDatabase, ReadProxy>();
        var proxy = (ReadProxy)wrapped;
        proxy.Inner = await fixture.GetStore();
        await using var database = new RedisLibrarianDatabase(fixture.Key, _ => ValueTask.FromResult(wrapped));
        const string first = """{"rank":1,"name":"old"}""";
        const string second = """{"rank":2,"name":"new"}""";
        await database.Execute(new([new LibrarianWrite("indexed", "row", first)]), ct);
        await rows.EnsureIndex("name", ct);
        int snapshots = 0;
        proxy.AfterBatchPrepare = async () =>
        {
            if (++snapshots == 1) await rows.AddItem("peer", first, ct);
        };
        var change = new LibrarianBatch([new("indexed", "row", second)], [new("indexed", "row", first)]);
        if (!await database.Execute(change, ct) || snapshots != 1 ||
            await rows.CountByIndex("name", "old", ct) != 1 || await rows.CountByIndex("name", "new", ct) != 1)
            throw new Exception("An unrelated write invalidated the refreshed row or its indexes.");

        await rows.EnsureIndex("extra", ct);
        proxy.AfterBatchPrepare = async () =>
        {
            proxy.AfterBatchPrepare = null;
            await rows.DeleteItem("row", ct);
        };
        var revert = new LibrarianBatch([new("indexed", "row", first)], [new("indexed", "row", second)]);
        if (await database.Execute(revert, ct) || await rows.GetItem("row", ct) != null)
            throw new Exception("A concurrent deletion was overwritten after schema refresh.");
    }

    [Test]
    public async Task Guarded_index_update_refreshes_a_schema_changed_by_another_host(CancellationToken ct)
    {
        await using var fixture = new RedisPersistenceFixture();
        var rows = await fixture.Database.GetContainer("indexed", ct);
        await rows.EnsureIndex("rank", ct);
        const string first = """{"rank":1,"name":"old"}""";
        const string second = """{"rank":2,"name":"new"}""";
        await fixture.Database.Execute(new([new LibrarianWrite("indexed", "row", first)]), ct);
        await using var other = fixture.CreateDatabase();
        var remote = await other.GetContainer("indexed", ct);
        await remote.EnsureIndex("name", ct);

        var change = new LibrarianBatch([new("indexed", "row", second)], [new("indexed", "row", first)]);
        if (!await fixture.Database.Execute(change, ct) || await fixture.Database.Execute(change, ct))
            throw new Exception("The guarded update did not commit exactly once.");
        if (await rows.CountByIndex("name", "old", ct) != 0 || await rows.CountByIndex("name", "new", ct) != 1 ||
            await rows.CountByIndex("rank", 1, ct) != 0 || await rows.CountByIndex("rank", 2, ct) != 1)
            throw new Exception("A refreshed index lost its membership change.");
    }

    [Test]
    public async Task Missing_document_guards_across_chunks_reject_the_whole_batch(CancellationToken ct)
    {
        await using var fixture = new RedisPersistenceFixture();
        var rows = await fixture.Database.GetContainer("guarded", ct);
        var guards = new LibrarianCondition[80];
        for (int i = 0; i < guards.Length; i++)
            guards[i] = new("guarded", "row" + i, null);

        var batch = new LibrarianBatch([new("guarded", "saved", "{}")], guards);
        await rows.AddItem("row79", "{}", ct);
        if (await fixture.Database.Execute(batch, ct) || await rows.GetItem("saved", ct) is not null)
            throw new Exception("A failed guard in the second chunk allowed a write.");
        await rows.DeleteItem("row79", ct);
        if (!await fixture.Database.Execute(batch, ct) || await rows.GetItem("saved", ct) != "{}")
            throw new Exception("The valid retry failed to commit.");
    }

    [Test]
    public async Task Hash_field_guards_cover_the_entire_document_batch(CancellationToken ct)
    {
        await using var fixture = new RedisPersistenceFixture();
        var execute = fixture.Database.CreateHashBatchExecutor("control");
        var docs = await fixture.Database.GetContainer("docs", ct);
        var writes = new LibrarianWrite[132];
        var guards = new LibrarianCondition[131];
        for (int i = 0; i < guards.Length; i++)
        {
            writes[i] = new("control", "Field" + i, "");
            guards[i] = new("control", "field" + i, "");
        }
        writes[^1] = new("docs", "row", "{}");
        if (!await execute(new(writes), ct)) throw new Exception("Initial hash batch failed.");
        var changes = new LibrarianWrite[] { new("control", "Field0", null), new("control", "other", "1"), new("docs", "row", "null") };
        guards[^1] = new("control", "FIELD130", null);
        if (await execute(new(changes, guards), ct) || await docs.GetItem("row", ct) != "{}")
            throw new Exception("A late field conflict committed document changes.");
        guards[^1] = new("control", "FIELD130", "");
        if (!await execute(new(changes, guards), ct) || await docs.GetItem("row", ct) != "null" ||
            !await execute(new([], [new("control", "field0", null), new("control", "OTHER", "1")]), ct))
            throw new Exception("Conditional hash updates or deletion failed.");
    }

    [Test]
    public async Task Conditional_indexed_updates_preserve_original_ids_and_membership(CancellationToken ct)
    {
        await using var fixture = new RedisPersistenceFixture();
        var rows = await fixture.Database.GetContainer("items", ct);
        await rows.EnsureIndex("rank", ct);
        const string initial = "{\"rank\":1}", updated = "{\"rank\":2}";
        await rows.AddItem("Original", initial, ct);
        var batch = new LibrarianBatch([new("items", "ORIGINAL", updated), new("items", "Created", updated)],
            [new("items", "original", initial), new("items", "created", null)]);
        if (!await fixture.Database.Execute(batch, ct)) throw new Exception("Conditional update and insert were rejected.");
        var ids = await rows.GetAllIds(ct);
        if (ids.Count != 2 || !ids.Contains("Original") || !ids.Contains("Created") ||
            await rows.CountByIndex("rank", 1, ct) != 0 || await rows.CountByIndex("rank", 2, ct) != 2)
            throw new Exception("The indexed batch changed an existing ID or lost index membership.");
    }

    [Test]
    public async Task A_conflict_in_the_last_preparation_group_rejects_all_container_writes(CancellationToken ct)
    {
        await using var fixture = new RedisPersistenceFixture();
        var writes = new LibrarianWrite[10];
        var conditions = new LibrarianCondition[10];
        for (int i = 0; i < writes.Length; i++)
        {
            string name = "group" + i;
            var rows = await fixture.Database.GetContainer(name, ct);
            await rows.EnsureIndex("key", ct);
            writes[i] = new(name, "row", "{\"key\":1}");
            conditions[i] = new(name, "row", null);
        }
        var last = await fixture.Database.GetContainer("group9", ct);
        await last.AddItem("row", "{\"key\":0}", ct);
        if (await fixture.Database.Execute(new LibrarianBatch(writes, conditions), ct))
            throw new Exception("A late conflict committed the batch.");
        var first = await fixture.Database.GetContainer("group0", ct);
        if (await first.CountItems(ct) != 0) throw new Exception("An earlier group was partially written.");
        await last.DeleteItem("row", ct);
        if (!await fixture.Database.Execute(new LibrarianBatch(writes, conditions), ct) || await last.CountByIndex("key", 1, ct) != 1)
            throw new Exception("The retry lost the indexed write in the last group.");
    }

    [Test]
    public async Task Wide_index_updates_flush_all_fields_before_the_next_row(CancellationToken ct)
    {
        await using var fixture = new RedisPersistenceFixture();
        var rows = await fixture.Database.GetContainer("wide", ct);
        var fields = new System.Collections.Generic.Dictionary<string, int>();
        for (int i = 0; i < 70; i++)
        {
            string path = "field" + i;
            fields[path] = i;
            await rows.EnsureIndex(path, ct);
        }
        string all = System.Text.Json.JsonSerializer.Serialize(fields);
        var populate = new LibrarianBatch([new("wide", "first", all), new("wide", "second", "{}")]);
        var swap = new LibrarianBatch([new("wide", "first", "{}"), new("wide", "second", all)]);
        if (!await fixture.Database.Execute(populate, ct) || !await fixture.Database.Execute(swap, ct))
            throw new Exception("Unconditional wide batch failed.");
        foreach (var (path, value) in fields)
        {
            var matches = await rows.FindByIndex<System.Text.Json.JsonElement>(path, value, cancellationToken: ct);
            if (matches.Items.Count != 1 || matches.Items[0].GetProperty(path).GetInt32() != value)
                throw new Exception("A buffered index field was applied to the wrong row.");
        }
        if (!await fixture.Database.Execute(new LibrarianBatch([new("wide", "second", null)]), ct) ||
            await rows.CountByIndex("field69", 69, ct) != 0)
            throw new Exception("A buffered index entry survived deletion.");
    }

    [Test]
    [Arguments("name")]
    [Arguments("na:mé")]
    public async Task Prepared_batch_uses_the_right_old_index_fields_for_each_row(string path, CancellationToken ct)
    {
        await using var fixture = new RedisPersistenceFixture();
        ILibrarianContainer rows = await fixture.Database.GetContainer("rows", ct);
        string first = "{\"" + path + "\":1}";
        string second = "{\"" + path + "\":2}";
        await rows.AddItem("a", first, ct);
        await rows.AddItem("b", second, ct);
        await rows.EnsureIndex(path, ct);
        var batch = new LibrarianBatch([new("rows", "b", first), new("rows", "a", null)],
            [new("rows", "a", first)]);
        if (!await fixture.Database.Execute(batch, ct) || await rows.CountByIndex(path, 2, ct) != 0 ||
            await rows.CountByIndex(path, 1, ct) != 1 || await rows.GetItem("b", ct) != first)
            throw new Exception("The batch did not maintain the index after updating and deleting different rows.");
    }

    [Test]
    public async ValueTask Indexed_read_conflicts_are_bounded_and_the_container_recovers(CancellationToken cancellationToken)
    {
        await using var fixture = new RedisPersistenceFixture();
        IDatabase real = await fixture.GetStore();
        ILibrarianContainer writer = await fixture.Database.GetContainer("items", cancellationToken: cancellationToken);
        await writer.AddItem("one", "{\"name\":\"test\"}", cancellationToken: cancellationToken);
        await writer.EnsureIndex("name", cancellationToken: cancellationToken);
        IDatabase wrapped = DispatchProxy.Create<IDatabase, ReadProxy>();
        var proxy = (ReadProxy)wrapped;
        proxy.Inner = real;
        await using var database = new RedisLibrarianDatabase(fixture.Key, _ => ValueTask.FromResult(wrapped));
        ILibrarianContainer reader = await database.GetContainer("items", cancellationToken: cancellationToken);
        var conflicts = 0;
        proxy.AfterRange = async () =>
        {
            conflicts++;
            await writer.UpdateItemStrict("one", "{\"name\":\"test\",\"amount\":" + conflicts + "}", cancellationToken: cancellationToken);
        };
        try
        {
            await reader.FindByIndex<RedisRow>("name", "test", cancellationToken: cancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);
            throw new Exception("Continuously changing index returned an inconsistent snapshot.");
        }
        catch (TimeoutException ex) when (ex.Message.Contains("index repeatedly changed", StringComparison.Ordinal)) { }
        if (conflicts != 8) throw new Exception("Conflict retry budget was not enforced.");
        proxy.AfterRange = null;
        if ((await reader.FindByIndex<RedisRow>("name", "test", cancellationToken: cancellationToken)).Items.Count != 1)
            throw new Exception("Conflict left the container unusable.");
    }

    [Test]
    public async Task PausedBatchAllowsIndependentCommitsAndUnloadingWaits(CancellationToken ct)
    {
        await using var fixture = new RedisPersistenceFixture();
        IDatabase wrapped = DispatchProxy.Create<IDatabase, ReadProxy>();
        var proxy = (ReadProxy)wrapped;
        proxy.Inner = await fixture.GetStore();
        await using var database = new RedisLibrarianDatabase(fixture.Key, _ => ValueTask.FromResult(wrapped));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        proxy.AfterBatchPrepare = async () =>
        {
            proxy.AfterBatchPrepare = null;
            entered.SetResult();
            await release.Task;
        };
        Task<bool> slow = database.Execute(new LibrarianBatch([new LibrarianWrite("slow", "row", "one")]), ct).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            var peer = new LibrarianBatch([new LibrarianWrite("peer", "row", "two")]);
            if (!await database.Execute(peer, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(2), ct))
                throw new Exception("A separate batch could not commit.");
            Task<bool> unload = database.UnloadContainer("slow", ct).AsTask();
            if (unload.IsCompleted) throw new Exception("Unloading retired the handle during an active batch.");
            release.SetResult();
            if (!await slow || !await unload) throw new Exception("The batch or pending unload was lost.");
        }
        finally { release.TrySetResult(); }
    }

    [Test]
    public async Task BatchRechecksUnindexedConditionsAndNewIndexesAtCommit(CancellationToken ct)
    {
        await using var fixture = new RedisPersistenceFixture();
        ILibrarianContainer items = await fixture.Database.GetContainer("items", ct);
        IDatabase wrapped = DispatchProxy.Create<IDatabase, ReadProxy>();
        var proxy = (ReadProxy)wrapped;
        proxy.Inner = await fixture.GetStore();
        await using var database = new RedisLibrarianDatabase(fixture.Key, _ => ValueTask.FromResult(wrapped));
        const string row = "{\"name\":\"value\"}";
        proxy.AfterBatchPrepare = async () =>
        {
            proxy.AfterBatchPrepare = null;
            await items.AddItem("guard", row, ct);
        };
        var conditional = new LibrarianBatch([new LibrarianWrite("items", "item", row)],
            [new LibrarianCondition("items", "guard", null)]);
        if (await database.Execute(conditional, ct) || await items.GetItem("item", ct) != null)
            throw new Exception("A concurrent write bypassed the unindexed document condition.");

        // The failed conditional batch observed an empty schema. Install an index
        // through the other handle before the next batch uses that cached hint.
        await items.EnsureIndex("name", ct);
        if (!await database.Execute(new LibrarianBatch([new LibrarianWrite("items", "item", row)]), ct) ||
            await items.CountByIndex("name", "value", ct) != 2)
            throw new Exception("The batch committed without maintaining the newly installed index.");
    }

    [Test]
    public async ValueTask Cancellation_interrupts_a_stalled_index_read(CancellationToken cancellationToken)
    {
        await using var fixture = new RedisPersistenceFixture();
        ILibrarianContainer writer = await fixture.Database.GetContainer("items", cancellationToken: cancellationToken);
        await writer.AddItem("one", "{\"name\":\"test\"}", cancellationToken: cancellationToken);
        await writer.EnsureIndex("name", cancellationToken: cancellationToken);
        IDatabase wrapped = DispatchProxy.Create<IDatabase, ReadProxy>();
        var proxy = (ReadProxy)wrapped;
        proxy.Inner = await fixture.GetStore();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        proxy.AfterRange = async () => { entered.SetResult(); await release.Task; };
        await using var database = new RedisLibrarianDatabase(fixture.Key, _ => ValueTask.FromResult(wrapped));
        ILibrarianContainer reader = await database.GetContainer("items", cancellationToken: cancellationToken);
        using var stop = new CancellationTokenSource();
        Task reading = reader.FindByIndex<RedisRow>("name", "test", cancellationToken: stop.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);
            await stop.CancelAsync();
            try { await reading.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken: cancellationToken); throw new Exception("Read ignored cancellation."); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        finally { release.TrySetResult(); }
    }
}
