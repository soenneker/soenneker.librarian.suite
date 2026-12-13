using StackExchange.Redis;

namespace Soenneker.Librarian.Redis;

// Immutable names for one indexed path. Values and document IDs are never cached.
internal sealed class RedisBatchIndex
{
    internal readonly string Path;
    internal readonly string Field;
    internal readonly string SortField;
    internal readonly RedisKey Index;
    internal readonly RedisKey Distinct;
    internal readonly RedisKey Present;
    private readonly string _bucketPrefix;

    internal RedisBatchIndex(string prefix, string path, bool compact)
    {
        string segment = RedisIndexValue.KeySegment(path);
        Path = path;
        Field = "index:" + segment;
        SortField = "sort:" + segment;
        Index = prefix + Field;
        Distinct = compact ? default : prefix + "distinct:" + segment;
        Present = prefix + "present:" + segment;
        _bucketPrefix = prefix + "bucket:" + segment + ":";
    }

    internal RedisKey Bucket(string? value) => value is null ? default : _bucketPrefix + value;
}
