using System.Collections.Generic;
using Soenneker.Librarian.Abstractions.Transactions;

namespace Soenneker.Librarian.Redis;

// One group per container, shared by all attempts of a batch.
internal sealed class RedisBatchGroup
{
    internal string Name = null!;
    internal RedisLibrarianContainer Container = null!;
    internal readonly List<LibrarianWrite> Writes = [];
    internal readonly List<LibrarianCondition> Conditions = [];
    internal int SnapshotPosition;
}
