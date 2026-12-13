using Soenneker.Librarian.Abstractions.Queries;
using Soenneker.Librarian.Abstractions.Transactions;
using System.Diagnostics;
using Soenneker.Librarian.Redis;
using StackExchange.Redis;

internal static class RedisBenchmarks
{
    internal static void Encoding()
    {
        // Prebox keys so this measures encoding, excluding the public object-parameter call site's boxing.
        object[] values = [decimal.MinValue, -1.2345678901234567890123456789m, 0m, 1m, decimal.MaxValue];
        Console.WriteLine("Operation,MedianMicroseconds,BytesPerOperation");
        AuditBenchmarks.Measure("Redis-decimal-key", i => RedisIndexValue.Encode(values[i % values.Length]).Length, 100000);
        AuditBenchmarks.Measure("Redis-safe-key-segment", _ => RedisIndexValue.KeySegment("flywheel.jobs").Length, 100000);
    }

    internal static async Task Run()
    {
        string connectionString = Environment.GetEnvironmentVariable("LIBRARIAN_TEST_REDIS")
            ?? throw new InvalidOperationException("Set LIBRARIAN_TEST_REDIS to an existing test Redis server.");
        using var connection = await ConnectionMultiplexer.ConnectAsync(connectionString);
        IDatabase store = connection.GetDatabase();
        string name = "librarian-benchmark-" + Guid.NewGuid().ToString("N");
        await using var database = new RedisLibrarianDatabase(name, _ => ValueTask.FromResult(store));
        try
        {
            Console.WriteLine("Operation,MedianMicroseconds,ProcessBytesPerOperation,CommandsPerOperation");
            var backfill = await database.GetContainer("backfill");
            for (int i = 0; i < 100; i++)
                await backfill.AddItem(i.ToString(), """{"p0":1,"p1":1,"p2":1,"p3":1,"p4":1,"p5":1}""");
            var varied = await database.GetContainer("varied");
            for (int i = 0; i < 100; i++)
                await varied.AddItem(i.ToString(), $$"""{"p0":{{i}},"p1":{{i}},"p2":{{i}},"p3":{{i}},"p4":{{i}},"p5":{{i}}}""");
            int index = 0;
            await Measure("Redis-build-index-100", async _ =>
            {
                await backfill.EnsureIndex("p" + index++);
                return index;
            }, connection, 1);
            index = 0;
            await Measure("Redis-build-varied-index-100", async _ =>
            {
                await varied.EnsureIndex("p" + index++);
                return index;
            }, connection, 1);
            if (await backfill.CountByIndex("p5", 1) != 100 || await varied.CountByIndex("p5", 99) != 1)
                throw new Exception("Redis index backfill missed a row.");

            var container = await database.GetContainer("rows");
            for (var i = 0; i < 100; i++)
                await container.AddItem(i.ToString(), $"{{\"score\":{i},\"group\":\"same\",\"payload\":\"0\"}}");
            var root = container.BuildQueryable<Row>();
            if (await root.Count(row => row.Score == 50, CancellationToken.None) != 1 || await root.Count(row => row.Group == "same", CancellationToken.None) != 100)
                throw new Exception("Redis benchmark result mismatch.");
            // Warm schemas before measuring calls; mutations change only an unindexed payload.
            string[] json = ["{\"score\":50,\"group\":\"same\",\"payload\":\"0\"}", "{\"score\":50,\"group\":\"same\",\"payload\":\"1\"}"];
            await Measure("Redis-equality-count", _ => root.Count(row => row.Score == 50, CancellationToken.None), connection);
            await Measure("Redis-equality-page-10", async _ => (await root.Where(row => row.Group == "same").Take(10).ToArray(default)).Length, connection);
            var page = root.Where(row => row.Group == "same").Take(100);
            var projection = page.Select(row => row.Score);
            await Measure("Redis-list-100", async _ => (await page.ToList(default)).Count, connection);
            await Measure("Redis-projected-list-100", async _ => (await projection.ToList(default)).Count, connection);
            await Measure("Redis-update-unchanged-index-values", async i => (await container.UpdateItemStrict("50", json[i % 2])).Length, connection);
            var current = (await container.GetItemWithVersion("50"))!;
            await Measure("Redis-conditional-update-unchanged-index-values", async i =>
            {
                current = await container.UpdateItemIfVersion("50", json[i % 2], current.Version)
                    ?? throw new Exception("Unexpected version conflict.");
                return current.Document.Length;
            }, connection);
            if (await root.Count(row => row.Score == 50, CancellationToken.None) != 1 || await root.Count(row => row.Group == "same", CancellationToken.None) != 100)
                throw new Exception("Redis benchmark indexes changed.");
            string[] changed = ["""{"score":101,"group":"same"}""", """{"score":102,"group":"same"}"""];
            await Measure("Redis-index-change", async i => (await container.UpdateItemStrict("0", changed[i % 2])).Length, connection);
            await container.UpdateItemStrict("0", changed[1]);
            LibrarianBatch[] batches =
            [
                new([new("rows", "0", changed[0])], [new("rows", "0", changed[1])]),
                new([new("rows", "0", changed[1])], [new("rows", "0", changed[0])])
            ];
            await Measure("Redis-guarded-index-change", async i =>
                await database.Execute(batches[i % 2]) ? 1 : throw new Exception("Guarded update rejected."), connection);
            const int writers = 16, iterations = 40;
            async Task Write(string id)
            {
                for (int i = 0; i < iterations; i++)
                    await container.UpdateItemStrict(id, changed[i % 2]);
            }
            await Measure("Redis-index-change-16-writers", async _ =>
            {
                await Task.WhenAll(Enumerable.Range(0, writers).Select(i => Write(i.ToString())));
                return writers * iterations;
            }, connection, 1, writers * iterations);
            if (await root.Count(row => row.Score == 102, CancellationToken.None) != writers ||
                await root.Count(row => row.Score == 101, CancellationToken.None) != 0)
                throw new Exception("Redis contended updates left inconsistent indexes.");
            var payloads = Enumerable.Range(0, writers * 2)
                .Select(i => $$"""{"score":{{200 + i}},"group":"same"}""").ToArray();
            async Task WriteShared(int writer)
            {
                for (int i = 0; i < iterations; i++)
                    await container.UpdateItemStrict("0", payloads[writer * 2 + i % 2]);
            }
            await Measure("Redis-index-change-shared-row-16-writers", async _ =>
            {
                await Task.WhenAll(Enumerable.Range(0, writers).Select(WriteShared));
                return writers * iterations;
            }, connection, 1, writers * iterations);
            if (await root.Count(row => row.Score >= 200, CancellationToken.None) != 1 ||
                await root.Count(row => row.Score == 102, CancellationToken.None) != writers - 1)
                throw new Exception("Redis shared-row updates left inconsistent indexes.");
            await Measure("Redis-all-ids-100", async _ => (await container.GetAllIds()).Count, connection);
            await Measure("Redis-all-items-100", async _ => (await container.GetAllItems()).Count, connection);
            int inserted = 0;
            await Measure("Redis-indexed-insert", async i =>
                (await container.AddItem("insert-" + inserted++, json[i % 2])).Length, connection);
            if (await root.Count(row => row.Score == 50, CancellationToken.None) != inserted + 1)
                throw new Exception("Redis insert lost an index entry.");
        }
        finally
        {
            // Delete only the unique namespace created by this invocation; the server is caller-owned.
            foreach (var endpoint in connection.GetEndPoints())
                await foreach (RedisKey key in connection.GetServer(endpoint).KeysAsync(pattern: "librarian:{" + name + "}:containers:*"))
                    await store.KeyDeleteAsync(key);
        }
    }

    private static async Task Measure(string name, Func<int, ValueTask<int>> action, ConnectionMultiplexer connection,
        int iterations = 200, int operationsPerIteration = 1)
    {
        int count = iterations * operationsPerIteration;
        for (var i = 0; i < Math.Min(30, iterations); i++) await action(i);
        double[] times = new double[5], bytes = new double[5], commands = new double[5];
        long checksum = 0;
        for (var round = 0; round < 5; round++)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            long allocated = GC.GetTotalAllocatedBytes(true);
            long operations = connection.OperationCount;
            long start = Stopwatch.GetTimestamp();
            for (var i = 0; i < iterations; i++) checksum += await action(i);
            times[round] = Stopwatch.GetElapsedTime(start).TotalMicroseconds / count;
            commands[round] = (connection.OperationCount - operations) / (double)count;
            bytes[round] = (GC.GetTotalAllocatedBytes(true) - allocated) / (double)count;
        }
        Array.Sort(times); Array.Sort(bytes); Array.Sort(commands);
        Console.WriteLine($"{name},{times[2]:F3},{bytes[2]:F0},{commands[2]:F2}");
        GC.KeepAlive(checksum);
    }
}
