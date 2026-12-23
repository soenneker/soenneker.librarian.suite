using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Soenneker.Librarian.Abstractions;
using Soenneker.Librarian.Abstractions.Transactions;
using SurrealDb.Net;
using SurrealDb.Net.Models.Response;
using Soenneker.Asyncs.Semaphores;

namespace Soenneker.Librarian.SurrealDb;

public sealed class SurrealDbLibrarianDatabase : ILibrarianDatabase
{
    private readonly ISurrealDbClient _client;
    private readonly bool _ownsClient;
    private readonly AsyncSemaphore _gate = new(1);
    private readonly Dictionary<string, SurrealDbLibrarianContainer> _containers = new(StringComparer.Ordinal);
    private volatile bool _disposed;
    internal string Key { get; }
    internal const string FailedCondition = "LIBRARIAN_CONDITION_FAILED_75CC7E";

    public SurrealDbLibrarianDatabase(IConfiguration configuration) : this(
        configuration["Librarian:SurrealDb:ConnectionString"] ?? throw new InvalidOperationException("Missing Librarian:SurrealDb:ConnectionString."),
        configuration["Librarian:SurrealDb:Key"] ?? "librarian") { }
    public SurrealDbLibrarianDatabase(string connectionString, string key = "librarian")
        : this(new SurrealDbClient(SurrealDbOptions.Create().FromConnectionString(connectionString).Build()), key) { _ownsClient = true; }
    public SurrealDbLibrarianDatabase(ISurrealDbClient client, string key = "librarian")
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        _client = client;
        Key = SurrealDbIndexValue.Hex(key);
    }
    internal void Check(CancellationToken token = default) { ObjectDisposedException.ThrowIf(_disposed, this); token.ThrowIfCancellationRequested(); }
    internal async ValueTask<SurrealDbResponse> Query(string sql, IReadOnlyDictionary<string, object?>? parameters, CancellationToken token)
    {
        Check(token);
        return (await _client.RawQuery(sql, parameters, token).ConfigureAwait(false)).EnsureAllOks();
    }
    internal async ValueTask<bool> CommitScript(string script, Dictionary<string, object?> parameters, CancellationToken token)
    {
        Check(token);
        parameters["librarian_guard"] = Key;
        parameters["librarian_nonce"] = Guid.NewGuid().ToString("N");
        SurrealDbResponse response = await _client.RawQuery(script, parameters, token).ConfigureAwait(false);
        if (response.Errors.OfType<SurrealDbErrorResult>().Any(error => error.Details == FailedCondition || error.Details == "An error occurred: " + FailedCondition)) return false;
        response.EnsureAllOks();
        if (response.Count == 0 || !response.GetValue<bool>(response.Count - 1)) throw new InvalidOperationException("SurrealDB did not confirm the commit.");
        return true;
    }

    public async ValueTask<ILibrarianContainer> GetContainer(string containerName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containerName);
        var lease = await _gate.Acquire(cancellationToken).ConfigureAwait(false);
        try
        {
            Check(cancellationToken);
            if (!_containers.TryGetValue(containerName, out SurrealDbLibrarianContainer? container))
            {
                string table = "librarian_" + Key + "_" + SurrealDbIndexValue.Hex(containerName);
                await Query("DEFINE TABLE IF NOT EXISTS librarian_guards SCHEMALESS; DEFINE TABLE IF NOT EXISTS " + table + " SCHEMALESS;", null, cancellationToken).ConfigureAwait(false);
                _containers.Add(containerName, container = new SurrealDbLibrarianContainer(this, table));
            }
            return container;
        }
        finally { lease.Dispose(); }
    }
    public async ValueTask<bool> Execute(LibrarianBatch batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        batch.ValidateConcurrency(supportsVersions: true);
        Check(cancellationToken);
        if (batch.Writes.Count == 0) return true;
        var writes = batch.Writes;
        int capacity = 2; // Guard and nonce
        for (int i = 0; i < writes.Count; i++)
        {
            LibrarianWrite write = writes[i];
            capacity += (write.Value is null ? 1 : 6) + (write.ExpectedVersion is null ? 0 : 1);
        }

        var parameters = new Dictionary<string, object?>(capacity);
        // Keep only the statement inputs across awaits. Bind and validate each write in order.
        SurrealDbMutation[] mutations = ArrayPool<SurrealDbMutation>.Shared.Rent(writes.Count);
        string script;
        try
        {
            for (int i = 0; i < writes.Count; i++)
            {
                LibrarianWrite write = writes[i];
                var container = (SurrealDbLibrarianContainer)await GetContainer(write.Container, cancellationToken).ConfigureAwait(false);
                mutations[i] = container.Prepare(write.Id, write.Value, write.CreateOnly ? "add" : "", write.ExpectedVersion, i.ToString(), parameters);
            }
            script = SurrealDbMutation.Script(mutations.AsSpan(0, writes.Count));
        }
        finally
        {
            ArrayPool<SurrealDbMutation>.Shared.Return(mutations, clearArray: true);
        }
        return await CommitScript(script, parameters, cancellationToken).ConfigureAwait(false);
    }
    public ValueTask Save(CancellationToken cancellationToken = default) { Check(cancellationToken); return ValueTask.CompletedTask; }
    public ValueTask MarkDirty(string containerName, CancellationToken cancellationToken = default) => Save(cancellationToken);
    public async ValueTask<bool> UnloadContainer(string containerName, CancellationToken cancellationToken = default)
    {
        var lease = await _gate.Acquire(cancellationToken).ConfigureAwait(false);
        try { Check(cancellationToken); if (!_containers.Remove(containerName, out var container)) return false; container.Dispose(); return true; }
        finally { lease.Dispose(); }
    }
    public async ValueTask DisposeAsync()
    {
        var lease = await _gate.Acquire().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var container in _containers.Values) container.Dispose();
            _containers.Clear();
            if (_ownsClient) await _client.DisposeAsync().ConfigureAwait(false);
        }
        finally { lease.Dispose(); }
    }
}
