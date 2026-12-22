using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Dtos.IdValuePair;
using Soenneker.Librarian.Abstractions;
using Soenneker.Librarian.Abstractions.Queries;
using SurrealDb.Net.Models.Response;

namespace Soenneker.Librarian.SurrealDb;

internal sealed partial class SurrealDbLibrarianContainer(SurrealDbLibrarianDatabase database, string table) : ILibrarianContainer
{
    private volatile bool _disposed;
    private void Check(CancellationToken token = default) { ObjectDisposedException.ThrowIf(_disposed, this); database.Check(token); }
    public void Dispose() => _disposed = true;
    public IQueryable<T> BuildQueryable<T>() { Check(); return new LibrarianQueryable<T>(new SurrealDbQueryProvider<T>(this)); }

    internal SurrealDbMutation Prepare(string id, string? document, string mode, string? version, string suffix, Dictionary<string, object?> values)
    {
        string idParameter = "id" + suffix;
        ArgumentNullException.ThrowIfNull(id);
        values[idParameter] = SurrealDbIndexValue.Hex(id);
        string? expected = null;
        if (version is not null)
        {
            expected = "expected" + suffix;
            values[expected] = version;
        }
        if (document is null) return new SurrealDbMutation(table, idParameter, null, mode, expected);
        string prefix = "w" + suffix;
        using JsonDocument parsed = JsonDocument.Parse(document);
        values[prefix + "document"] = document;
        values[prefix + "original"] = id;
        values[prefix + "sort"] = values[idParameter];
        values[prefix + "revision"] = Guid.NewGuid().ToString("N");
        // A separate scalar map preserves exact JSON and ordinal/decimal index ordering without native type coercion.
        var keys = new Dictionary<string, string>();
        Flatten(parsed.RootElement, "", keys);
        values[prefix + "keys"] = keys;
        return new SurrealDbMutation(table, idParameter, prefix, mode, expected);
    }
    private static void Flatten(JsonElement element, string path, Dictionary<string, string> values)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                // Dotted keys cannot be addressed by the public dotted-path index contract.
                string name = property.Name;
                if (name.Contains('.') || name.Length == 0) continue;
                Flatten(property.Value, path.Length == 0 ? name : path + "." + name, values);
            }
        }
        else if (path.Length != 0 && element.ValueKind != JsonValueKind.Array)
            values[SurrealDbIndexValue.Hex(path, "k")] = SurrealDbIndexValue.Encode(element);
    }
    public async ValueTask<LibrarianItem<string>?> GetItemWithVersion(string id, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        ArgumentNullException.ThrowIfNull(id);
        var values = new Dictionary<string, object?> { ["id"] = SurrealDbIndexValue.Hex(id) };
        SurrealDbResponse response = await database.Query($"SELECT VALUE [document, revision] FROM type::record('{table}', $id);", values, cancellationToken).ConfigureAwait(false);
        string[]? item = response.GetValues<string[]>(0).SingleOrDefault();
        return item is null ? null : new LibrarianItem<string>(item[0], item[1]);
    }
    public async ValueTask<string?> GetItem(string id, CancellationToken cancellationToken = default) => (await GetItemWithVersion(id, cancellationToken).ConfigureAwait(false))?.Document;
    public async ValueTask<string> GetItemStrict(string id, CancellationToken cancellationToken = default) => await GetItem(id, cancellationToken).ConfigureAwait(false) ?? throw new KeyNotFoundException($"Document '{id}' does not exist.");
    private async ValueTask<string?> Mutate(string id, string? document, string mode, string? version, CancellationToken token)
    {
        Check(token);
        var values = new Dictionary<string, object?>((document is null ? 3 : 8) + (version is null ? 0 : 1));
        SurrealDbMutation mutation = Prepare(id, document, mode, version, "", values);
        bool committed = await database.CommitScript(SurrealDbMutation.Script([mutation]), values, token).ConfigureAwait(false);
        return committed ? document is null ? "deleted" : (string)values["wrevision"]! : null;
    }
    public async ValueTask<string> AddItem(string id, string document, CancellationToken cancellationToken = default)
    {
        if (!await TryAdd(id, document, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException($"Document '{id}' already exists.");
        return document;
    }

    public async ValueTask<bool> TryAdd(string id, string document, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        return await Mutate(id, document, "add", null, cancellationToken).ConfigureAwait(false) is not null;
    }
    public async ValueTask<string?> UpdateItem(string id, string document, CancellationToken cancellationToken = default)
    { ArgumentNullException.ThrowIfNull(document); return await Mutate(id, document, "update", null, cancellationToken).ConfigureAwait(false) is null ? null : document; }
    public async ValueTask<string> UpdateItemStrict(string id, string document, CancellationToken cancellationToken = default) => await UpdateItem(id, document, cancellationToken).ConfigureAwait(false) ?? throw new KeyNotFoundException($"Document '{id}' does not exist.");
    public async ValueTask DeleteItem(string id, CancellationToken cancellationToken = default) => _ = await Mutate(id, null, "delete", null, cancellationToken).ConfigureAwait(false);
    public async ValueTask<LibrarianItem<string>?> UpdateItemIfVersion(string id, string document, string version, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document); ArgumentException.ThrowIfNullOrWhiteSpace(version);
        string? next = await Mutate(id, document, "update", version, cancellationToken).ConfigureAwait(false);
        return next is null ? null : new LibrarianItem<string>(document, next);
    }
    public async ValueTask<bool> DeleteItemIfVersion(string id, string version, CancellationToken cancellationToken = default)
    { ArgumentException.ThrowIfNullOrWhiteSpace(version); return await Mutate(id, null, "delete", version, cancellationToken).ConfigureAwait(false) is not null; }
    public async ValueTask<List<string>> GetAllItems(CancellationToken cancellationToken = default)
    { Check(cancellationToken); return (await database.Query($"SELECT VALUE document FROM {table};", null, cancellationToken).ConfigureAwait(false)).GetValues<string>(0).ToList(); }
    public async ValueTask<List<string>> GetAllIds(CancellationToken cancellationToken = default)
    { Check(cancellationToken); return (await database.Query($"SELECT VALUE original FROM {table};", null, cancellationToken).ConfigureAwait(false)).GetValues<string>(0).ToList(); }
    public async ValueTask<List<IdValuePair>> GetLibrarianItems(CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        return (await database.Query($"SELECT VALUE [original,document] FROM {table};", null, cancellationToken).ConfigureAwait(false))
            .GetValues<string[]>(0).Select(row => new IdValuePair { Id = row[0], Value = row[1] }).ToList();
    }
    public async ValueTask<int> CountItems(CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        return checked((int)(await database.Query($"SELECT VALUE count() FROM {table} GROUP ALL;", null, cancellationToken).ConfigureAwait(false)).GetValues<long>(0).SingleOrDefault());
    }
    public async ValueTask DeleteAllItems(CancellationToken cancellationToken = default)
    { Check(cancellationToken); await database.CommitScript(SurrealDbMutation.ClearTable(table), new Dictionary<string, object?>(2), cancellationToken).ConfigureAwait(false); }
}
