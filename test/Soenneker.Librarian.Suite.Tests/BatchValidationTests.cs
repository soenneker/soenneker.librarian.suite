using System;
using System.Threading.Tasks;
using Soenneker.Librarian.Abstractions.Transactions;
using static Soenneker.Librarian.Suite.Tests.DocumentProviderAssertions;
using System.Threading;

namespace Soenneker.Librarian.Suite.Tests;

public sealed class BatchValidationTests
{
    [Test]
    public async Task Snapshot_providers_reject_native_concurrency_options_before_writing(CancellationToken cancellationToken)
    {
        foreach (string provider in new[] { "memory", "filesystem" })
        {
            await using var fixture = new BatchFixture(provider);
            foreach (LibrarianWrite write in new[] { new LibrarianWrite("items", "a", "value", "version"), new LibrarianWrite("items", "a", "value", CreateOnly: true) })
            {
                try { await fixture.Database.Execute(new LibrarianBatch([write]), cancellationToken: cancellationToken); throw new Exception("Unsupported concurrency silently ignored."); }
                catch (NotSupportedException) { }
            }
            Check(await (await fixture.Database.GetContainer("items", cancellationToken: cancellationToken)).CountItems(cancellationToken: cancellationToken) == 0, "Rejected batch wrote data.");
        }
    }
    [Test]
    [Arguments(8)]
    [Arguments(9)]
    [Arguments(128)]
    [Arguments(129)]
    public void Duplicate_validation_preserves_address_semantics(int size)
    {
        var writes = new LibrarianWrite[size];
        var conditions = new LibrarianCondition[size];
        for (int i = 0; i < size; i++)
        {
            writes[i] = new("rows", i.ToString(), "new");
            conditions[i] = new("rows", i.ToString(), "old");
        }
        writes[0] = new("Rows", "Key", "new");
        writes[1] = new("rows", "Key", "new");
        conditions[1] = new("rows", "Key", "old");
        var copy = new LibrarianBatch(writes, conditions);
        writes[^1] = new("rows", "KEY", "new");
        conditions[^1] = new("rows", "KEY", "old");
        Check(copy.Writes[^1].Id == (size - 1).ToString() && copy.Conditions[^1].Id == (size - 1).ToString(), "Input changes escaped into a batch.");
        try { _ = new LibrarianBatch(writes); throw new Exception("Duplicate write accepted."); } catch (ArgumentException) { }
        try { _ = new LibrarianBatch([], conditions); throw new Exception("Duplicate condition accepted."); } catch (ArgumentException) { }
    }

    [Test]
    public void Batch_validation_rejects_duplicates_and_conflicting_options()
    {
        foreach (LibrarianWrite[] writes in new[] {
            new[] { new LibrarianWrite("items", "a", "1"), new LibrarianWrite("items", "A", "2") },
            new[] { new LibrarianWrite("items", "a", null, CreateOnly: true) },
            new[] { new LibrarianWrite("items", "a", "1", "version", CreateOnly: true) },
            new[] { new LibrarianWrite("items", "a", "1", " ") } })
        {
            try { _ = new LibrarianBatch(writes); throw new Exception("Invalid batch accepted."); } catch (ArgumentException) { }
        }
    }
}
