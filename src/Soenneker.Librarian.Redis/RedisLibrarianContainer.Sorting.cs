using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using StackExchange.Redis;

namespace Soenneker.Librarian.Redis;

public sealed partial class RedisLibrarianContainer
{
    // Older index definitions have scalar fields but no deterministic value+ID sort fields.
    private async ValueTask EnsureSortFields(IDatabase store, string path, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (await store.SetContainsAsync(SortSchema, path).NoSync()) return;
            var (version, ids, entries) = await ReadSetFields(store, Present(path), [Field(path)], token).NoSync();
            token.ThrowIfCancellationRequested();
            ITransaction transaction = Transaction(store, version);
            var commands = new List<Task>();
            string field = SortField(path);
            for (var i = 0; i < entries.Length; i++)
                if (!entries[i].IsNull)
                    commands.Add(transaction.HashSetAsync(Document(ids[i]), field, (string?)entries[i] + "!" + ids[i]));
            commands.Add(transaction.SetAddAsync(SortSchema, path));
            commands.Add(ChangeVersion(transaction));
            if (await Commit(transaction, commands).NoSync()) return;
        }
    }
}
