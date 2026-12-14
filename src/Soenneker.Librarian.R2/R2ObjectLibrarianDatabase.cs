using System;
using System.Collections.Concurrent;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Librarian.Abstractions;
using Soenneker.Cloudflare.R2.Abstract;
using Soenneker.Cloudflare.R2;

namespace Soenneker.Librarian.R2;

/// <summary>A multi-owner R2 database storing one versioned object per document. Point operations perform no startup load.</summary>
/// <remarks>Writes persist immediately. Conditional deletes retain tombstones. Multi-document transactions, LINQ and secondary
/// indexes are unsupported; use the snapshot provider only when its single-owner and whole-database semantics are intended.</remarks>
public sealed class R2ObjectLibrarianDatabase(ICloudflareR2ObjectStore store, string key = "librarian") : ILibrarianDatabase
{
    private static readonly UTF8Encoding StorageEncoding = new(false, true);
    private readonly ConcurrentDictionary<string, R2ObjectLibrarianContainer> _containers = new(StringComparer.Ordinal);
    private readonly string _prefix = "librarian/" + Segment(key) + "/";
    private bool _disposed;

    internal static string Segment(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        int length = StorageEncoding.GetByteCount(value);
        if (length > 512) return Convert.ToHexString(StorageEncoding.GetBytes(value));
        Span<byte> bytes = stackalloc byte[length];
        StorageEncoding.GetBytes(value, bytes);
        return Convert.ToHexString(bytes);
    }

    public ValueTask<ILibrarianContainer> GetContainer(string containerName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(containerName);
        return ValueTask.FromResult<ILibrarianContainer>(_containers.GetOrAdd(containerName,
            static (name, state) => new R2ObjectLibrarianContainer(state.store, state._prefix + Segment(name) + "/"), (store, _prefix)));
    }

    public ValueTask Save(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        return ValueTask.CompletedTask;
    }

    public ValueTask MarkDirty(string containerName, CancellationToken cancellationToken = default) => Save(cancellationToken);

    public ValueTask<bool> UnloadContainer(string containerName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_containers.TryRemove(containerName, out R2ObjectLibrarianContainer? container)) return ValueTask.FromResult(false);
        container.Dispose();
        return ValueTask.FromResult(true);
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        foreach (R2ObjectLibrarianContainer container in _containers.Values) container.Dispose();
        _containers.Clear();
        return ValueTask.CompletedTask;
    }
}
