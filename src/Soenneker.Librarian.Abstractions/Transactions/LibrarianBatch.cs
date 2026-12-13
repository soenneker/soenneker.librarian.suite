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
    private const int StackLimit = 128;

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
        var addresses = size > StackLimit ? new HashSet<(string Container, string Id)>(size, AddressComparer) : null;
        // One-based indexes into the immutable copies, capped at 50% load.
        Span<byte> slots = size is > LinearLimit and <= StackLimit ? stackalloc byte[StackLimit * 2] : [];
        slots.Clear();
        for (int i = 0; i < writeArray.Length; i++)
        {
            LibrarianWrite write = writeArray[i];
            ArgumentNullException.ThrowIfNull(write);
            Validate(write.Container, write.Id, writeArray, i, slots, addresses);
            _requiresVersions |= write.ExpectedVersion is not null || write.CreateOnly;
            if (write.ExpectedVersion is not null)
                ArgumentException.ThrowIfNullOrWhiteSpace(write.ExpectedVersion);
            if (write.CreateOnly && (write.Value is null || write.ExpectedVersion is not null))
                throw new ArgumentException("Create-only writes require a document and cannot specify a version.",
                    nameof(writes));
        }

        addresses?.Clear();
        slots.Clear();
        for (int i = 0; i < conditionArray.Length; i++)
        {
            LibrarianCondition condition = conditionArray[i];
            ArgumentNullException.ThrowIfNull(condition);
            Validate(condition.Container, condition.Id, conditionArray, i, slots, addresses);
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

    private static void Validate(string container, string id, object[] entries, int index, Span<byte> slots,
        HashSet<(string Container, string Id)>? addresses)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(container);
        ArgumentNullException.ThrowIfNull(id);
        if (addresses is not null)
        {
            if (!addresses.Add((container, id))) Duplicate(container, id);
            return;
        }

        if (slots.IsEmpty)
        {
            for (int j = 0; j < index; j++)
                if (Matches(entries[j], container, id)) Duplicate(container, id);
            return;
        }

        int slot = AddressComparer.GetHashCode((container, id)) & (slots.Length - 1);
        while (slots[slot] != 0)
        {
            if (Matches(entries[slots[slot] - 1], container, id)) Duplicate(container, id);
            slot = (slot + 1) & (slots.Length - 1);
        }
        slots[slot] = (byte)(index + 1);
    }

    private static bool Matches(object entry, string container, string id)
    {
        if (entry is LibrarianWrite write)
            return container == write.Container && StringComparer.OrdinalIgnoreCase.Equals(id, write.Id);
        var condition = (LibrarianCondition)entry;
        return container == condition.Container && StringComparer.OrdinalIgnoreCase.Equals(id, condition.Id);
    }

    private static void Duplicate(string container, string id) =>
        throw new ArgumentException($"Duplicate document '{id}' in container '{container}'.");
}
