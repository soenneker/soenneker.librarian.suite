using Soenneker.Atomics.ValueBools;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Bson;
using MongoDB.Driver;
using Soenneker.Dtos.IdValuePair;
using Soenneker.Librarian.Abstractions;
using Soenneker.Librarian.Abstractions.Serialization;

namespace Soenneker.Librarian.Mongo;

internal sealed partial class MongoLibrarianContainer(string name, MongoLibrarianDatabase database, string? partition)
    : ILibrarianContainer
{
    private ValueAtomicBool _disposed = new(false);
    private IMongoCollection<BsonDocument> Store => database.Collection(name);

    private void Check(CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed.Value, this);
        database.Check(token);
    }

    public void Dispose() => _disposed.TrySetTrue();

    private FilterDefinition<BsonDocument> Scope => partition is null
        ? FilterDefinition<BsonDocument>.Empty
        : Builders<BsonDocument>.Filter.Eq("partitionKey", partition);

    internal static string Identity(string id, string? partition = null)
    {
        (string Id, string Partition) address = LibrarianDocumentJson.Address(id, partition);
        return address.Partition == address.Id ? address.Id : address.Partition + ":" + address.Id;
    }

    private FilterDefinition<BsonDocument> Filter(string id) =>
        Builders<BsonDocument>.Filter.Eq("_id", Identity(id, partition));

    internal static BsonDocument Encode(string id, string json, string? partition = null)
    {
        BsonDocument document =
            MongoJsonValue.FromJson(LibrarianDocumentJson.Parse(id, json, partition)).AsBsonDocument;
        document["_id"] = Identity(id, partition);
        document["_librarianVersion"] = Guid.NewGuid().ToString("N");
        return document;
    }

    internal static string Json(BsonDocument document) => MongoJsonValue.ToJson(document, excludeMetadata: true);

    public IQueryable<T> BuildQueryable<T>()
    {
        Check();
        return new MongoQueryable<T>(database.BuildQueryable<T>(name, partition), Check);
    }

    public async ValueTask<bool> TryAdd(string id, string document, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        BsonDocument encoded = Encode(id, document, partition);
        try
        {
            UpdateResult result = await Store.UpdateOneAsync(Filter(id), new BsonDocument("$setOnInsert", encoded),
                new UpdateOptions { IsUpsert = true }, cancellationToken).NoSync();
            return result.UpsertedId is not null;
        }
        catch (MongoWriteException e) when (e.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    public async ValueTask<string> AddItem(string id, string document, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        try
        {
            await Store.InsertOneAsync(Encode(id, document, partition), cancellationToken: cancellationToken)
                       .NoSync();
        }
        catch (MongoWriteException e) when (e.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            throw new InvalidOperationException($"Document '{id}' already exists.", e);
        }

        return document;
    }

    public async ValueTask<string?> UpdateItem(string id, string document,
        CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        BsonDocument next = Encode(id, document, partition);
        ReplaceOneResult result = await Store.ReplaceOneAsync(Filter(id), next, cancellationToken: cancellationToken)
                                             .NoSync();
        return result.MatchedCount == 0 ? null : document;
    }

    public async ValueTask<string> UpdateItemStrict(string id, string document,
        CancellationToken cancellationToken = default) =>
        await UpdateItem(id, document, cancellationToken).NoSync() ??
        throw new KeyNotFoundException($"Document '{id}' does not exist.");

    public async ValueTask DeleteItem(string id, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        await Store.DeleteOneAsync(Filter(id), cancellationToken).NoSync();
    }

    public async ValueTask<string?> GetItem(string id, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        BsonDocument? value = await Store.Find(Filter(id)).FirstOrDefaultAsync(cancellationToken).NoSync();
        return value is null ? null : Json(value);
    }

    public async ValueTask<string> GetItemStrict(string id, CancellationToken cancellationToken = default) =>
        await GetItem(id, cancellationToken).NoSync() ??
        throw new KeyNotFoundException($"Document '{id}' does not exist.");

    public async ValueTask<string?[]> GetItems(IReadOnlyList<string> ids, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0) return [];
        var addresses = new string[ids.Count];
        for (int i = 0; i < addresses.Length; i++) addresses[i] = Identity(ids[i], partition);
        using IAsyncCursor<BsonDocument> cursor = await Store.Find(Builders<BsonDocument>.Filter.In("_id", addresses))
            .ToCursorAsync(cancellationToken).NoSync();
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        while (await cursor.MoveNextAsync(cancellationToken).NoSync())
            foreach (BsonDocument row in cursor.Current) found.Add(row["_id"].AsString, Json(row));
        var result = new string?[addresses.Length];
        for (int i = 0; i < result.Length; i++) result[i] = found.GetValueOrDefault(addresses[i]);
        return result;
    }

    public async ValueTask<int> CountItems(CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        return checked((int)await Store.CountDocumentsAsync(Scope, cancellationToken: cancellationToken)
                                       .NoSync());
    }

    private async ValueTask<List<T>> All<T>(Func<BsonDocument, T> project, CancellationToken token)
    {
        Check(token);
        using IAsyncCursor<BsonDocument> cursor = await Store.Find(Scope).ToCursorAsync(token).NoSync();
        var result = new List<T>();
        while (await cursor.MoveNextAsync(token).NoSync())
            foreach (BsonDocument row in cursor.Current) result.Add(project(row));
        return result;
    }

    public ValueTask<List<string>> GetAllItems(CancellationToken cancellationToken = default) =>
        All(Json, cancellationToken);

    public async ValueTask<List<string>> GetAllIds(CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        using IAsyncCursor<BsonDocument> cursor = await Store.Find(Scope)
            .Project(Builders<BsonDocument>.Projection.Include("_id")).ToCursorAsync(cancellationToken).NoSync();
        var ids = new List<string>();
        while (await cursor.MoveNextAsync(cancellationToken).NoSync())
            foreach (BsonDocument document in cursor.Current) ids.Add(document["_id"].AsString);
        return ids;
    }

    public ValueTask<List<IdValuePair>> GetLibrarianItems(CancellationToken cancellationToken = default) =>
        All(static value => new IdValuePair { Id = value["_id"].AsString, Value = Json(value) }, cancellationToken);

    public async ValueTask DeleteAllItems(CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        await Store.DeleteManyAsync(Scope, cancellationToken).NoSync();
    }
}
