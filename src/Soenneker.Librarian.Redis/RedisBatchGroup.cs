using System.Collections.Generic;
using Soenneker.Librarian.Abstractions.Transactions;

namespace Soenneker.Librarian.Redis;

// One group per container, shared by all attempts of a batch.
internal sealed class RedisBatchGroup(string name)
{
    internal readonly string Name = name;
    internal RedisLibrarianContainer Container = null!;
    internal readonly List<LibrarianWrite> Writes = [];
    internal readonly List<LibrarianCondition> Conditions = [];
    internal int SnapshotPosition;

    internal static Dictionary<string, RedisBatchGroup> Collect(LibrarianBatch batch)
    {
        var groups = new Dictionary<string, RedisBatchGroup>(System.StringComparer.Ordinal);
        for (int i = 0; i < batch.Writes.Count; i++)
        {
            LibrarianWrite write = batch.Writes[i];
            Get(write.Container).Writes.Add(write);
        }
        for (int i = 0; i < batch.Conditions.Count; i++)
        {
            LibrarianCondition condition = batch.Conditions[i];
            Get(condition.Container).Conditions.Add(condition);
        }
        return groups;

        RedisBatchGroup Get(string container)
        {
            if (!groups.TryGetValue(container, out RedisBatchGroup? group))
                groups.Add(container, group = new RedisBatchGroup(container));
            return group;
        }
    }
}
