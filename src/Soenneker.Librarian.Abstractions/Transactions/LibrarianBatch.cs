using System;
using System.Collections.Generic;
using System.Linq;

namespace Soenneker.Librarian.Abstractions.Transactions;

/// <summary>An immutable set of document preconditions and writes, committed together by a database.</summary>
/// <remarks>Unconditioned writes are upserts. MongoDB and Cosmos accept versions and create-only writes;
/// other providers accept raw-value conditions. Native providers reject raw-value conditions.
/// IDs differing only by case are conservatively treated as duplicates during batch validation.</remarks>
public sealed class LibrarianBatch
{
    private readonly bool _requiresVersions;
    private const int LinearLimit = 8;

    private static readonly IEqualityComparer<(string Container, string Id)> AddressComparer =
        EqualityComparer<(string Container, string Id)>.Create(
            static (a, b) => a.Container == b.Container && StringComparer.OrdinalIgnoreCase.Equals(a.Id, b.Id),
            static address => HashCode.Combine(StringComparer.Ordinal.GetHashCode(address.Container),
                StringComparer.OrdinalIgnoreCase.GetHashCode(address.Id)));

    /// <summary>Copies and validates the batch. Input collections can be reused after construction.</summary>
    public LibrarianBatch(IEnumerable<LibrarianWrite> writes, IEnumerable<LibrarianCondition>? conditions = null)
    {
        ArgumentNullException.ThrowIfNull(writes);
        LibrarianWrite[] writeArray = writes.ToArray();
        LibrarianCondition[] conditionArray = conditions?.ToArray() ?? [];
        int size = Math.Max(writeArray.Length, conditionArray.Length);
        var addresses = size > LinearLimit ? new HashSet<(string Container, string Id)>(size, AddressComparer) : null;
        for (int i = 0; i < writeArray.Length; i++)
        {
            LibrarianWrite write = writeArray[i];
            ArgumentNullException.ThrowIfNull(write);
            Validate(write.Container, write.Id, addresses);
            if (addresses is null)
                for (int j = 0; j < i; j++)
                    CheckDistinct(write.Container, write.Id, writeArray[j].Container, writeArray[j].Id);
            _requiresVersions |= write.ExpectedVersion is not null || write.CreateOnly;
            if (write.ExpectedVersion is not null)
                ArgumentException.ThrowIfNullOrWhiteSpace(write.ExpectedVersion);
            if (write.CreateOnly && (write.Value is null || write.ExpectedVersion is not null))
                throw new ArgumentException("Create-only writes require a document and cannot specify a version.",
                    nameof(writes));
        }

        addresses?.Clear();
        for (int i = 0; i < conditionArray.Length; i++)
        {
            LibrarianCondition condition = conditionArray[i];
            ArgumentNullException.ThrowIfNull(condition);
            Validate(condition.Container, condition.Id, addresses);
            if (addresses is null)
                for (int j = 0; j < i; j++)
                    CheckDistinct(condition.Container, condition.Id, conditionArray[j].Container, conditionArray[j].Id);
        }

        Writes = Array.AsReadOnly(writeArray);
        Conditions = Array.AsReadOnly(conditionArray);
    }

    /// <summary>Writes to apply after every condition succeeds.</summary>
    public IReadOnlyList<LibrarianWrite> Writes { get; }

    /// <summary>Raw-value conditions. Native MongoDB/Cosmos batches use ExpectedVersion or CreateOnly on writes instead.</summary>
    public IReadOnlyList<LibrarianCondition> Conditions { get; }

    /// <summary>Rejects concurrency options unsupported by this provider before it performs any writes.</summary>
    public void ValidateConcurrency(bool supportsVersions)
    {
        if (supportsVersions && Conditions.Count != 0)
            throw new NotSupportedException(
                "Native batches use ExpectedVersion or CreateOnly on each write, not raw-value conditions.");
        if (!supportsVersions && _requiresVersions)
            throw new NotSupportedException("This provider does not support versioned or create-only batch writes.");
    }

    private static void CheckDistinct(string container, string id, string otherContainer, string otherId)
    {
        if (container == otherContainer && StringComparer.OrdinalIgnoreCase.Equals(id, otherId))
            throw new ArgumentException($"Duplicate document '{id}' in container '{container}'.");
    }

    private static void Validate(string container, string id, HashSet<(string Container, string Id)>? addresses)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(container);
        ArgumentNullException.ThrowIfNull(id);
        if (addresses is not null && !addresses.Add((container, id)))
            throw new ArgumentException($"Duplicate document '{id}' in container '{container}'.");
    }
}