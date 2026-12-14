using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Dtos.IdValuePair;
using Turbopuffer.Exceptions;
using Turbopuffer.Models.Namespaces;

namespace Soenneker.Librarian.Turbopuffer;

internal sealed partial class TurbopufferLibrarianContainer
{
    public async ValueTask<string?[]> GetItems(IReadOnlyList<string> ids, CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0) return [];
        var documents = new Dictionary<string, string?>(Math.Min(ids.Count, 10000), StringComparer.Ordinal);
        foreach (string id in ids)
        {
            ValidateId(id);
            documents.TryAdd(id, null);
        }
        // A single query preserves a consistent view, including duplicate/missing input IDs.
        if (documents.Count > 10000) throw new ArgumentException("A turbopuffer bulk read supports at most 10,000 distinct IDs.", nameof(ids));
        var result = new string?[ids.Count];
        string[] unique = documents.Keys.ToArray();
        IReadOnlyList<Row> rows = await Query(Filter.In("id", unique), unique.Length, true, cancellationToken).ConfigureAwait(false);
        foreach (Row row in rows)
        {
            string id = Text(row, "id");
            if (!documents.TryGetValue(id, out string? previous)) throw new InvalidDataException("turbopuffer returned an unrequested document ID.");
            if (previous is not null) throw new ArgumentException("turbopuffer returned a duplicate document ID.");
            documents[id] = Text(row, DocumentAttribute);
        }
        for (int i = 0; i < ids.Count; i++) result[i] = documents.GetValueOrDefault(ids[i]);
        return result;
    }

    public async ValueTask<int> CountItems(CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        try
        {
            NamespaceQueryResponse response = await service.Query(new NamespaceQueryParams
            {
                AggregateBy = new Dictionary<string, AggregateBy> { ["count"] = AggregateBy.Count() },
                Consistency = new NamespaceQueryParamsConsistencyStrong()
            }, cancellationToken).ConfigureAwait(false);
            if (response.Aggregations is null || !response.Aggregations.TryGetValue("count", out JsonElement count))
                throw new InvalidDataException("turbopuffer returned no count aggregation.");
            return count.GetInt32();
        }
        catch (TurbopufferNotFoundException) { return 0; }
    }

    private async ValueTask<List<T>> ReadAll<T>(bool includeDocument, Func<string, Row, T> project, CancellationToken token)
    {
        Check(token);
        var result = new List<T>();
        string? cursor = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            IReadOnlyList<Row> page = await Query(cursor is null ? null : Filter.Gt("id", cursor), PageSize, includeDocument, token).ConfigureAwait(false);
            foreach (Row row in page)
            {
                string id = Text(row, "id");
                if (!seen.Add(id)) throw new InvalidDataException("turbopuffer returned a repeated document while paging.");
                result.Add(project(id, row));
                cursor = id;
            }
            if (page.Count < PageSize) return result;
        }
    }

    public ValueTask<List<string>> GetAllIds(CancellationToken cancellationToken = default) =>
        ReadAll(false, static (id, _) => id, cancellationToken);

    public ValueTask<List<string>> GetAllItems(CancellationToken cancellationToken = default) =>
        ReadAll(true, static (_, row) => Text(row, DocumentAttribute), cancellationToken);

    public ValueTask<List<IdValuePair>> GetLibrarianItems(CancellationToken cancellationToken = default) =>
        ReadAll(true, static (id, row) => new IdValuePair { Id = id, Value = Text(row, DocumentAttribute) }, cancellationToken);

    public async ValueTask DeleteAllItems(CancellationToken cancellationToken = default)
    {
        Check(cancellationToken);
        try
        {
            NamespaceWriteResponse response;
            do
            {
                Check(cancellationToken);
                response = await service.Write(new NamespaceWriteParams
                {
                    DeleteByFilter = Filter.NotEq("id", null!),
                    DeleteByFilterAllowPartial = true
                }, cancellationToken).ConfigureAwait(false);
                if (response.RowsRemaining == true && response.RowsAffected == 0)
                    throw new InvalidDataException("turbopuffer made no progress clearing the container.");
            } while (response.RowsRemaining == true);
        }
        catch (TurbopufferNotFoundException) { }
    }
}
