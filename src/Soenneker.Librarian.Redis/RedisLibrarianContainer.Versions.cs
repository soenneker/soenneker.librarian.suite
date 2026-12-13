using System;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Librarian.Abstractions;
using StackExchange.Redis;

namespace Soenneker.Librarian.Redis;

public sealed partial class RedisLibrarianContainer
{
    private static readonly RedisValue[] VersionedFields = ["json", "revision"];

    private const string InitializeRevisionScript = """
        local fields = redis.call('HMGET', KEYS[1], 'json', 'revision')
        if fields[1] == false then return false end
        if fields[2] == false then
            redis.call('HSET', KEYS[1], 'revision', ARGV[1])
            fields[2] = ARGV[1]
        end
        return fields
        """;

    public async ValueTask<LibrarianItem<string>?> GetItemWithVersion(string id, CancellationToken cancellationToken = default)
    {
        IDatabase store = await Store(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        RedisKey key = Document(Id(id));
        RedisValue[] fields = await store.HashGetAsync(key, VersionedFields).WaitAsync(cancellationToken);
        if (fields[0].IsNull) return null;
        if (!fields[1].IsNull) return new LibrarianItem<string>(fields[0].ToString(), fields[1].ToString());

        // Older rows get a revision on first access. Re-read both fields atomically
        // because a writer may have replaced or deleted the row after HMGET.
        RedisResult value = await store.ScriptEvaluateAsync(InitializeRevisionScript,
            [key], [Guid.NewGuid().ToString()]).WaitAsync(cancellationToken);
        if (value.IsNull) return null;
        var parts = (RedisResult[])value!;
        return new LibrarianItem<string>((string)parts[0]!, (string)parts[1]!);
    }

    public async ValueTask<LibrarianItem<string>?> UpdateItemIfVersion(string id, string document, string version,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        string next = Guid.NewGuid().ToString();
        return await Mutate("update", id, document, cancellationToken, version, next)
            ? new LibrarianItem<string>(document, next) : null;
    }

    public ValueTask<bool> DeleteItemIfVersion(string id, string version, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        return Mutate("delete", id, null, cancellationToken, version);
    }
}
