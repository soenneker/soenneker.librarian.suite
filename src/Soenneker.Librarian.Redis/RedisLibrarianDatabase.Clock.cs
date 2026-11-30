using System;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using StackExchange.Redis;

namespace Soenneker.Librarian.Redis;

public sealed partial class RedisLibrarianDatabase
{
    private readonly RedisKey _clockKey;

    /// <summary>Reads UTC time from the primary owning this database's Redis Cluster hash slot, without scripts.</summary>
    public async ValueTask<DateTimeOffset> GetServerTime(CancellationToken cancellationToken = default)
    {
        IDatabase store = await GetStore(cancellationToken).NoSync();
        // Resolve the slot on each call using the multiplexer's current topology.
        IServer server = store.Multiplexer.GetServer(_clockKey, flags: CommandFlags.DemandMaster)
            ?? throw new InvalidOperationException("Redis primary could not be resolved.");
        DateTime time = await server.TimeAsync(CommandFlags.DemandMaster).WaitAsync(cancellationToken).NoSync();
        return new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc));
    }
}
