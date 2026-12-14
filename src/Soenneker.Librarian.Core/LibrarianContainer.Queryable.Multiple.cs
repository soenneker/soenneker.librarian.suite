using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using Soenneker.Librarian.Core.Indexes;

namespace Soenneker.Librarian.Core;

public sealed partial class LibrarianContainer
{
    // Called under _mutationGate. Intersect index keys before accessing document JSON.
    private IndexPage QueryMultipleIndexes<T>(QueryPlan plan, CancellationToken cancellationToken)
    {
        int length = 1 + (plan.AdditionalFilters?.Count ?? 0);
        InlineBuffer<IndexFilter> filterBuffer = default;
        InlineBuffer<DocumentIndex> indexBuffer = default;
        Span<IndexFilter> filters = length <= 8 ? ((Span<IndexFilter>)filterBuffer)[..length] : new IndexFilter[length];
        Span<DocumentIndex> indexes = length <= 8 ? indexBuffer : new DocumentIndex[length];
        filters[0] = plan.PrimaryFilter;
        if (plan.AdditionalFilters is { } additional)
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(additional).CopyTo(filters[1..]);
        foreach (IndexFilter filter in filters)
            if (_automaticIndexes.TryGetValue((typeof(T), filter.Property), out AutomaticIndex? existing)
                && existing.Index.Count(filter) == 0) return IndexPage.Empty;
        PrepareAutomaticIndexes<T>(filters, plan.CountOnly ? null : plan.OrderProperty, cancellationToken);
        int driver = 0, smallest = int.MaxValue;
        for (var i = 0; i < length; i++)
        {
            indexes[i] = GetAutomaticIndex<T>(filters[i].Property, cancellationToken).Index;
            int count = indexes[i].Count(filters[i]);
            if (count < smallest) { driver = i; smallest = count; }
        }
        if (smallest <= plan.Skip) return IndexPage.Empty;

        bool needsSort = !plan.CountOnly && plan.OrderProperty is { } order && order != filters[driver].Property;
        DocumentIndex? orderIndex = needsSort ? GetAutomaticIndex<T>(plan.OrderProperty!, cancellationToken).Index : null;
        DocumentIndex driverIndex = indexes[driver];
        IndexFilter driverFilter = filters[driver];
        if (needsSort)
        {
            var orderedFilter = new IndexFilter(plan.OrderProperty!);
            int orderedDriver = -1;
            for (var i = 0; i < length; i++)
                if (filters[i].Property == plan.OrderProperty) { orderedFilter = filters[i]; orderedDriver = i; break; }
            // Broad predicates and small ordered pages are cheaper to stream in order than to collect and sort all matches.
            // Sparse predicates still start from the smallest candidate set.
            double expectedReads = ((double)plan.Skip + plan.Take) * orderIndex!.Count(orderedFilter) / smallest;
            if (expectedReads < smallest)
            {
                driver = orderedDriver;
                driverIndex = orderIndex;
                driverFilter = orderedFilter;
                needsSort = false;
            }
        }
        if (!needsSort) return CaptureMatches(plan, indexes[..length], filters, driver, driverIndex, driverFilter, smallest, cancellationToken);
        // Resolve the order key once per match, outside the sort comparisons.
        var pool = ArrayPool<(string Id, IndexKey Key)>.Shared;
        var matches = pool.Rent(Math.Min(smallest, 256));
        int countMatches = 0;
        try
        {
            foreach (string id in driverIndex.Candidates(driverFilter, false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Matches(id, indexes[..length], filters, driver)) continue;
                if (countMatches == matches.Length)
                {
                    var larger = pool.Rent(checked(countMatches * 2));
                    matches.CopyTo(larger, 0);
                    pool.Return(matches, clearArray: true);
                    matches = larger;
                }
                orderIndex!.TryGetKey(id, out IndexKey key);
                matches[countMatches++] = (id, key);
            }

            int take = Math.Min(plan.Take, Math.Max(0, countMatches - plan.Skip));
            if (take == 0) return IndexPage.Empty;
            matches.AsSpan(0, countMatches).Sort(static (left, right) =>
            {
                int comparison = left.Key.CompareTo(right.Key);
                return comparison != 0 ? comparison : StringComparer.OrdinalIgnoreCase.Compare(left.Id, right.Id);
            });
            cancellationToken.ThrowIfCancellationRequested();
            string[] documents = ArrayPool<string>.Shared.Rent(take);
            int start = plan.Descending ? countMatches - plan.Skip - 1 : plan.Skip;
            int step = plan.Descending ? -1 : 1;
            for (var i = 0; i < take; i++) documents[i] = _items[matches[start + i * step].Id];
            return new IndexPage(documents, take);
        }
        finally
        {
            Array.Clear(matches, 0, countMatches);
            pool.Return(matches);
        }
    }

    private static bool Matches(string id, ReadOnlySpan<DocumentIndex> indexes, ReadOnlySpan<IndexFilter> filters, int driver)
    {
        for (var i = 0; i < filters.Length; i++)
        {
            if (i == driver) continue;
            if (!indexes[i].TryGetKey(id, out IndexKey key) || !filters[i].Matches(key)) return false;
        }
        return true;
    }

    private IndexPage CaptureMatches(QueryPlan plan, ReadOnlySpan<DocumentIndex> indexes, ReadOnlySpan<IndexFilter> filters,
        int driver, DocumentIndex driverIndex, IndexFilter driverFilter, int smallest, CancellationToken cancellationToken)
    {
        string[]? documents = plan.CountOnly ? null : ArrayPool<string>.Shared.Rent(Math.Min(smallest - plan.Skip, plan.Take));
        var countMatches = 0;
        var written = 0;
        try
        {
            foreach (string id in driverIndex.Candidates(driverFilter, plan.OrderProperty is not null && plan.Descending))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Matches(id, indexes, filters, driver)) continue;
                countMatches++;
                if (countMatches > plan.Skip && documents is not null) documents[written++] = _items[id];
                if ((long)countMatches >= (long)plan.Skip + plan.Take) break;
            }
            plan.Count = Math.Min(plan.Take, Math.Max(0, countMatches - plan.Skip));
            if (written == 0) return IndexPage.Empty;
            var page = new IndexPage(documents!, written);
            documents = null; // Transfer ownership to the caller's page lease.
            return page;
        }
        finally
        {
            if (documents is not null)
            {
                Array.Clear(documents, 0, written);
                ArrayPool<string>.Shared.Return(documents);
            }
        }
    }
}
