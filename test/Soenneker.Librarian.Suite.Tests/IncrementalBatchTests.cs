using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Librarian.Abstractions;
using Soenneker.Librarian.Abstractions.Transactions;

namespace Soenneker.Librarian.Suite.Tests;

[NotInParallel]
public class IncrementalBatchTests
{

    [Test]
    public async ValueTask Batch_updates_only_changed_automatic_index_entries_and_preserves_no_op_indexes(CancellationToken cancellationToken)
    {
        await using var fixture = new BatchFixture("memory");
        ILibrarianContainer items = await fixture.Database.GetContainer("items", cancellationToken: cancellationToken);
        for (var i = 0; i < 100; i++) await items.AddItem(i.ToString(), "{\"score\":1}", cancellationToken: cancellationToken);
        await items.EnsureIndex("score", cancellationToken: cancellationToken);
        IQueryable<IncrementalBatchRow> query = items.BuildQueryable<IncrementalBatchRow>();
        Check(query.Count(row => row.Score == 1) == 100);
        IncrementalBatchRow.Created = 0;
        await fixture.Database.Execute(new LibrarianBatch([new LibrarianWrite("items", "0", "{\"score\":2}"), new LibrarianWrite("items", "1", null)]), cancellationToken: cancellationToken);
        Check(IncrementalBatchRow.Created == 1 && query.Count(row => row.Score == 1) == 98 && IncrementalBatchRow.Created == 1);
        Check(await items.CountRangeByIndex("score", 2, 2, cancellationToken: cancellationToken) == 1);
        await fixture.Database.Execute(new LibrarianBatch([new LibrarianWrite("items", "0", "{\"score\":2}"), new LibrarianWrite("items", "absent", null)]), cancellationToken: cancellationToken);
        Check(query.Count(row => row.Score == 2) == 1 && IncrementalBatchRow.Created == 1);
    }

    [Test]
    public async ValueTask Failed_filesystem_persistence_preserves_both_explicit_and_automatic_indexes(CancellationToken cancellationToken)
    {
        await using var fixture = new PersistenceFixture();
        ILibrarianContainer items = await fixture.Database.GetContainer("items", cancellationToken: cancellationToken);
        await items.AddItem("id", "{\"score\":1}", cancellationToken: cancellationToken);
        await items.EnsureIndex("score", cancellationToken: cancellationToken);
        IQueryable<IncrementalBatchRow> query = items.BuildQueryable<IncrementalBatchRow>();
        Check(query.Count(row => row.Score == 1) == 1);
        await fixture.Database.Save(cancellationToken: cancellationToken);
        fixture.Files.BeforeWrite = (_, _) => throw new System.IO.IOException("Injected failure");
        try
        {
            await fixture.Database.Execute(new LibrarianBatch([new LibrarianWrite("items", "id", "{\"score\":2}")]), cancellationToken: cancellationToken);
            throw new Exception("Expected persistence failure.");
        }
        catch (System.IO.IOException) { }
        finally { fixture.Files.BeforeWrite = null; }
        Check(query.Count(row => row.Score == 1) == 1 && await items.CountByIndex("score", 1, cancellationToken: cancellationToken) == 1);
    }

    [Test]
    public async Task Ordinary_and_batch_writes_invalidate_issued_versions_even_for_identical_values(CancellationToken ct)
    {
        await using var fixture = new BatchFixture("memory");
        var rows = await fixture.Database.GetContainer("items", ct);
        await rows.AddItem("id", "same", ct);
        var first = (await rows.GetItemWithVersion("id", ct))!;
        await rows.UpdateItemStrict("ID", "same", ct);
        Check(await rows.UpdateItemIfVersion("id", "stale", first.Version, ct) is null);
        var second = (await rows.GetItemWithVersion("id", ct))!;
        Check(await fixture.Database.Execute(new([new("items", "ID", "same")]), ct));
        Check(!await rows.DeleteItemIfVersion("id", second.Version, ct));
        var third = (await rows.GetItemWithVersion("id", ct))!;
        Check(third.Version != first.Version && third.Version != second.Version);
        Check(await rows.DeleteItemIfVersion("id", third.Version, ct));
    }

    [Test]
    public async Task Indexed_staging_survives_buffer_growth_and_partial_failure(CancellationToken ct)
    {
        await using var fixture = new BatchFixture("memory");
        var rows = await fixture.Database.GetContainer("items", ct);
        await rows.EnsureIndex("score", ct);
        var query = rows.BuildQueryable<IncrementalBatchRow>();
        Check(query.Count(row => row.Score == 1) == 0);
        var writes = Enumerable.Range(0, 600)
            .Select(i => new LibrarianWrite("items", i.ToString(), "{\"score\":" + i + "}")).ToArray();
        Check(await fixture.Database.Execute(new(writes), ct));
        Check(query.Count(row => row.Score >= 500) == 100 && await rows.CountByIndex("score", 599, ct) == 1);
        try
        {
            await fixture.Database.Execute(new([new("items", "0", "{\"score\":5}"), new("items", "1", "{\"score\":{}}")]), ct);
            throw new Exception("Invalid indexed data accepted.");
        }
        catch (ArgumentException) { }
        Check(await fixture.Database.Execute(new([new("items", "599", "{\"score\":5}")]), ct));
        Check(await rows.CountByIndex("score", 5, ct) == 2 && query.Count(row => row.Score == 0) == 1);
    }

    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Incremental batch indexes are incorrect or were rebuilt.");
    }
}
