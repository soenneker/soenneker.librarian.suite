using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Soenneker.Librarian.Abstractions.Queries;
using Soenneker.Librarian.Memory;
using Soenneker.Librarian.Postgres;
using Soenneker.Librarian.Redis;
using System.Threading;

namespace Soenneker.Librarian.Suite.Tests;

public class QueryPerformanceRegressionTests
{
    [Test]
    public async Task Reused_fallback_query_observes_live_closures(CancellationToken cancellationToken)
    {
        await using var database = new MemoryLibrarianDatabase(NullLogger<MemoryLibrarianDatabase>.Instance);
        var container = await database.GetContainer("rows", cancellationToken: cancellationToken);
        for (int i = 0; i < 5; i++) await container.AddItem(i.ToString(), "{\"score\":" + i + "}", cancellationToken: cancellationToken);
        int direction = 1;
        var query = container.BuildQueryable<ConformanceRow>().Take(5).OrderBy(row => row.Score * direction);
        if (!query.Select(row => row.Score).ToArray().SequenceEqual(new[] { 0, 1, 2, 3, 4 })) throw new Exception("Initial order differs");
        direction = -1;
        if (!query.Select(row => row.Score).ToArray().SequenceEqual(new[] { 4, 3, 2, 1, 0 })) throw new Exception("Cached delegate froze a captured value");
    }

    [Test]
    public async Task Reused_filters_preserve_closures_and_index_arguments_under_concurrency(CancellationToken ct)
    {
        await using var fixture = new BatchFixture("memory");
        var container = await fixture.Database.GetContainer("rows", ct);
        for (int i = 0; i < 16; i++) await container.AddItem(i.ToString(), "{\"score\":" + i + "}", ct);
        int divisor = 2;
        var root = container.BuildQueryable<ConformanceRow>().Take(16);
        var filter = root.Where(row => row.Score % divisor == 0);
        var indexed = root.Where((row, index) => index % divisor == 0).Select((row, index) => index + divisor);
        await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(async () =>
        {
            if (filter.Count() != 8 || await filter.Count(ct) != 8 || filter.ToArray().Length != 8 ||
                !(await indexed.ToArray(ct)).SequenceEqual(Enumerable.Range(2, 8)))
                throw new Exception("Concurrent filter returned incorrect results.");
        }, ct)));
        divisor = 4;
        if (filter.ToArray().Length != 4 || await filter.Count(ct) != 4 ||
            !(await indexed.ToArray(ct)).SequenceEqual(Enumerable.Range(4, 4)))
            throw new Exception("The optimized delegate froze captured values.");
    }

    [Test]
    public async Task Typed_parameters_bind_values_without_capturing_local_fields(CancellationToken cancellationToken)
    {
        await using var database = new MemoryLibrarianDatabase(NullLogger<MemoryLibrarianDatabase>.Instance);
        var container = await database.GetContainer("rows", cancellationToken: cancellationToken);
        for (int i = 0; i < 5; i++) await container.AddItem(i.ToString(), "{\"score\":" + i + "}", cancellationToken: cancellationToken);
        int minimum = 2;
        var query = container.BuildQueryable<ConformanceRow>().Where(minimum, (row, bound) => row.Score >= bound).OrderBy(row => row.Score);
        minimum = 4;
        if (!query.Select(row => row.Score).ToArray().SequenceEqual(new[] { 2, 3, 4 })) throw new Exception("Bound value changed");
        if (!query.Select(10, (row, offset) => row.Score + offset).ToArray().SequenceEqual(new[] { 12, 13, 14 })) throw new Exception("Typed projection differs");
    }

    [Test]
    public async Task Async_indexed_terminals_preserve_page_limits_and_live_values(CancellationToken ct)
    {
        await using var fixture = new BatchFixture("memory");
        var container = await fixture.Database.GetContainer("rows", ct);
        for (int i = 0; i < 12; i++) await container.AddItem(i.ToString(), "{\"score\":" + i + "}", ct);
        int minimum = 3;
        var query = container.BuildQueryable<ConformanceRow>().Where(row => row.Score >= minimum).OrderBy(row => row.Score);
        if ((await query.Skip(2).First(ct)).Score != 5 || (await query.Take(1).Single(ct)).Score != 3)
            throw new Exception("Indexed terminal ignored paging.");
        try { await query.SingleOrDefault(ct); throw new Exception("Multiple matches accepted."); }
        catch (InvalidOperationException) { }

        var projected = query.Select(row => row.Score);
        for (int i = 0; i < 9; i++) projected = projected.Skip(1);
        minimum = 1;
        if (await projected.Take(1).Count(ct) != 1 || await projected.Count(ct) != 2 ||
            await projected.LongCount(ct) != 2L || !await projected.Any(ct) || projected.Skip(2).Any() ||
            projected.LongCount() != 2L || projected.Count(score => score == 11) != 1)
            throw new Exception("Deep paging or a captured filter was lost.");
        minimum = 20;
        if (await query.FirstOrDefault(ct) is not null || await query.SingleOrDefault(ct) is not null)
            throw new Exception("Expected an empty page.");
        try { await query.First(ct); throw new Exception("Empty first accepted."); }
        catch (InvalidOperationException) { }
    }

    [Test]
    public async Task Equal_text_keys_remain_independent_when_rows_change(CancellationToken ct)
    {
        await using var fixture = new BatchFixture("memory");
        var rows = await fixture.Database.GetContainer("rows", ct);
        for (int i = 0; i < 100; i++)
            await rows.AddItem($"id{i}", "{\"name\":\"same\"}", ct);
        await rows.EnsureIndex("name", ct);
        var root = rows.BuildQueryable<ConformanceRow>();
        if (root.Count(row => row.Name == "same") != 100) throw new Exception("Missing duplicate keys.");
        for (int i = 0; i < 50; i++)
        {
            await rows.DeleteItem($"ID{i}", ct);
            await rows.UpdateItemStrict($"ID{i + 50}", "{\"name\":\"Same\"}", ct);
        }
        if (root.Any(row => row.Name == "same") || root.Count(row => row.Name == "Same") != 50 ||
            await rows.CountByIndex("name", "same", ct) != 0 || await rows.CountByIndex("name", "Same", ct) != 50)
            throw new Exception("Deleting or moving repeated keys corrupted index counts.");
    }

    [Test]
    public void Scalar_materializers_preserve_missing_defaults_and_nulls()
    {
        var redisProvider = new RedisQueryProvider<ConformanceRow>(null!);
        var redis = new LibrarianQueryable<ConformanceRow>(redisProvider);
        var postgresProvider = new PostgresQueryProvider<ConformanceRow>(null!);
        var postgres = new LibrarianQueryable<ConformanceRow>(postgresProvider);
        var redisNumber = RedisQueryPlan.Create(redis.Take(1).Select(row => row.Score).Expression, redisProvider).Projection!;
        var postgresNumber = PostgresQueryPlan.Create(postgres.Take(1).Select(row => row.Score).Expression, postgresProvider).Projection!;
        if (!Equals(redisNumber.Materialize([null]), 0) || !Equals(postgresNumber.Materialize([null]), 0)) throw new Exception("Missing numeric default differs");
        if (!Equals(redisNumber.Materialize(["123"]), 123) || !Equals(postgresNumber.Materialize(["123"]), 123)) throw new Exception("Numeric materialization differs");
        var redisText = RedisQueryPlan.Create(redis.Take(1).Select(row => row.Name).Expression, redisProvider).Projection!;
        var postgresText = PostgresQueryPlan.Create(postgres.Take(1).Select(row => row.Name).Expression, postgresProvider).Projection!;
        if (redisText.Materialize([null]) is not null || postgresText.Materialize([null]) is not null || redisText.Materialize(["null"]) is not null || postgresText.Materialize(["null"]) is not null) throw new Exception("Null reference default differs");
    }
}
