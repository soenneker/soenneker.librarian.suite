using System;
using System.Buffers.Binary;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Librarian.Abstractions.Transactions;
using Soenneker.Librarian.Redis;
using StackExchange.Redis;

namespace Soenneker.Librarian.Suite.Tests;

[NotInParallel("Redis")]
public class RedisCounterTests
{
    [Test]
    public async Task A_rejected_batch_leaves_counters_untouched(CancellationToken ct)
    {
        await using var fixture = new RedisPersistenceFixture();
        RedisLibrarianDatabase db = fixture.Database;
        var redis = await fixture.GetStore();
        long expires = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds();
        var increments = new RedisCounterIncrement[] { new("minute", 2, 1, expires), new("hour", 2, 1, expires) };
        var batch = new LibrarianBatch([new("docs", "row", "{}")], [new("docs", "row", null)]);
        if (!await db.ExecuteCounterBatch(batch, "control", increments, ct) ||
            await db.ExecuteCounterBatch(batch, "control", increments, ct))
            throw new Exception("The guarded write did not commit exactly once.");
        foreach (var counter in increments)
        {
            RedisKey key = db.GetCounterKey(counter.Name);
            var bytes = (byte[])(await redis.StringGetAsync(key))!;
            if (BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(8)) != 1 || await redis.KeyTimeToLiveAsync(key) is null)
                throw new Exception("A retry changed a counter or cleared its expiry.");
        }
    }

    [Test]
    public async Task Concurrent_counter_only_batches_preserve_each_slot(CancellationToken ct)
    {
        await using var fixture = new RedisPersistenceFixture();
        var db = fixture.Database;
        var redis = await fixture.GetStore();
        long expires = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds();
        var batch = new LibrarianBatch([]);
        var tasks = new Task<bool>[40];
        for (int i = 0; i < tasks.Length; i++)
            tasks[i] = db.ExecuteCounterBatch(batch, "control", [new("points", i % 2, 3, expires)], ct).AsTask();
        if (Array.Exists(await Task.WhenAll(tasks), committed => !committed))
            throw new Exception("Unconditional increments conflicted.");
        var bytes = (byte[])(await redis.StringGetAsync(db.GetCounterKey("points")))!;
        if (BinaryPrimitives.ReadInt32BigEndian(bytes) != 60 || BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(4)) != 60)
            throw new Exception("Concurrent increments lost updates.");
    }
}
