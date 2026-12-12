using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Soenneker.Librarian.Redis;
using StackExchange.Redis;

namespace Soenneker.Librarian.Suite.Tests;

public sealed class RedisFieldSnapshotTests
{
    [Test]
    public async Task Retried_snapshots_return_ordered_field_pairs(CancellationToken cancellationToken)
    {
        var store = new Mock<IDatabase>();
        RedisResult members = RedisResult.Create(new RedisResult[]
        {
            RedisResult.Create((RedisValue)"version"),
            RedisResult.Create(new RedisValue[] { "B", "A" })
        });
        RedisResult fields = RedisResult.Create(new RedisValue[] { "a", "first", "b", "second" });
        store.SetupSequence(db => db.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(),
                It.IsAny<RedisValue[]>(), CommandFlags.None))
            .ReturnsAsync(members)
            .ReturnsAsync(RedisResult.Create(RedisValue.Null))
            .ReturnsAsync(members)
            .ReturnsAsync(fields);

        await using var database = new RedisLibrarianDatabase("test", _ => ValueTask.FromResult(store.Object));
        var container = await database.GetContainer("items", cancellationToken);
        var items = await container.GetLibrarianItems(cancellationToken);
        if (items.Count != 2 || items[0].Id != "a" || items[0].Value != "first" || items[1].Id != "b" || items[1].Value != "second")
            throw new InvalidOperationException("The field snapshot lost the row or column order.");
    }
}
