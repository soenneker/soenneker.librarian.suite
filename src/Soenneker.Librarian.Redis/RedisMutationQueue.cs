using Soenneker.Asyncs.Semaphores;
using StackExchange.Redis;

namespace Soenneker.Librarian.Redis;

internal sealed class RedisMutationQueue
{
    internal readonly AsyncSemaphore Gate = new(1);
    internal int Users;
    internal RedisValue[]? Previous;
}
