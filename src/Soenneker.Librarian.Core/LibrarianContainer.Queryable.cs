using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using Soenneker.Librarian.Abstractions.Queries;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Threading;
using Microsoft.Extensions.Logging;
using Soenneker.Extensions.ValueTask;
using Soenneker.Librarian.Core.Indexes;
using Soenneker.Librarian.Abstractions.Serialization;

namespace Soenneker.Librarian.Core;

public sealed partial class LibrarianContainer
{
    private readonly Dictionary<(Type, PropertyInfo), AutomaticIndex> _automaticIndexes = new();
    private readonly Dictionary<Type, AutomaticIndexGroup> _automaticIndexGroups = new();
    private KeyValuePair<string, string>[]? _queryScanSnapshot;
    internal void CheckQueryLifetime() => ThrowIfDisposed();

    internal async ValueTask<IEnumerable<T>> QuerySource<T>(QueryPlan? plan, CancellationToken cancellationToken = default)
    {
        if (plan is not null)
        {
            using IndexPage page = await QueryPage<T>(plan, cancellationToken).NoSync();
            return QueryValues<T>(page, plan, cancellationToken);
        }
        KeyValuePair<string, string>[] snapshot;
        using (await _mutationGate.Lock(cancellationToken).NoSync())
        {
            ThrowIfDisposed();
            snapshot = _queryScanSnapshot ??= _items.ToArray();
        }
        return Scan<T>(snapshot, cancellationToken);
    }

    internal IEnumerable<T> QuerySourceSync<T>(QueryPlan? plan, CancellationToken cancellationToken = default)
    {
        if (plan is not null)
        {
            using IndexPage page = QueryPageSync<T>(plan, cancellationToken);
            return QueryValues<T>(page, plan, cancellationToken);
        }
        KeyValuePair<string, string>[] snapshot;
        using (_mutationGate.LockSync(cancellationToken))
        {
            ThrowIfDisposed();
            snapshot = _queryScanSnapshot ??= _items.ToArray();
        }
        return Scan<T>(snapshot, cancellationToken);
    }

    private static IEnumerable<T> QueryValues<T>(IndexPage page, QueryPlan plan, CancellationToken cancellationToken)
    {
        if (page.Count == 0) return Array.Empty<T>();
        // An owned raw snapshot preserves consistency and can be enumerated repeatedly without retaining a pool lease.
        var json = new string[page.Count];
        Array.Copy(page.Documents, json, page.Count);
        IEnumerable<T> values = ScanValues<T>(json, cancellationToken);
        return plan.ResidualPredicate is Expression<Func<T, bool>> predicate
            ? values.Where(QueryFunction<T, bool>.Get(predicate)) : values;
    }

    private static IEnumerable<T> ScanValues<T>(string[] json, CancellationToken cancellationToken)
    {
        foreach (string document in json)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = LibrarianJson.Deserialize<T>(document);
            if (value is not null) yield return value;
        }
    }

    private IEnumerable<T> Scan<T>(KeyValuePair<string, string>[] snapshot, CancellationToken cancellationToken)
    {
        foreach ((string id, string json) in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            T? value;
            try { value = LibrarianJson.Deserialize<T>(json); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to deserialize item ({id})", id);
                continue;
            }
            if (value is not null) yield return value;
        }
    }

    internal async ValueTask<IReadOnlyList<T>> QuerySnapshot<T>(QueryPlan plan, CancellationToken cancellationToken = default)
    {
        using IndexPage page = await QueryPage<T>(plan, cancellationToken).NoSync();
        return DeserializePage<T>(page, cancellationToken);
    }

    internal IReadOnlyList<T> QuerySnapshotSync<T>(QueryPlan plan, CancellationToken cancellationToken = default)
    {
        using IndexPage page = QueryPageSync<T>(plan, cancellationToken);
        return DeserializePage<T>(page, cancellationToken);
    }

    private IndexPage QueryPageSync<T>(QueryPlan plan, CancellationToken cancellationToken)
    {
        using (_mutationGate.LockSync(cancellationToken))
            return QueryPageLocked<T>(plan, cancellationToken);
    }

    private async ValueTask<IndexPage> QueryPage<T>(QueryPlan plan, CancellationToken cancellationToken = default)
    {
        using (await _mutationGate.Lock(cancellationToken).NoSync())
            return QueryPageLocked<T>(plan, cancellationToken);
    }

    private IndexPage QueryPageLocked<T>(QueryPlan plan, CancellationToken cancellationToken)
    {
        IndexPage page;
        ThrowIfDisposed();
        if (plan.Empty || plan.Take == 0) return IndexPage.Empty;
        if (plan.AdditionalFilters is not null || plan.OrderProperty is { } order && order != plan.Property)
        {
            page = QueryMultipleIndexes<T>(plan, cancellationToken);
        }
        else
        {
            AutomaticIndex automatic = GetAutomaticIndex<T>(plan.Property, cancellationToken);
            bool equality = plan.Minimum is { } && plan.Minimum == plan.Maximum && plan.IncludeMinimum && plan.IncludeMaximum;
            if (plan.CountOnly)
            {
                int count = equality ? automatic.Index.Count(plan.Minimum!.Value)
                    : automatic.Index.CountRange(plan.Minimum, plan.Maximum, plan.IncludeMinimum, plan.IncludeMaximum);
                plan.Count = Math.Min(plan.Take, Math.Max(0, count - plan.Skip));
                return IndexPage.Empty;
            }
            page = equality && !plan.Descending
                ? automatic.Index.Equal(plan.Minimum!.Value, _items, plan.Skip, plan.Take, default)
                : automatic.Index.Range(plan.Minimum, plan.Maximum, plan.Descending, _items, plan.Skip, plan.Take, default, plan.IncludeMinimum, plan.IncludeMaximum);
        }
        return page;
    }

    private AutomaticIndex GetAutomaticIndex<T>(PropertyInfo property, CancellationToken cancellationToken = default)
    {
        (Type, PropertyInfo property) key = (typeof(T), property);
        if (_automaticIndexes.TryGetValue(key, out AutomaticIndex? automatic)) return automatic;
        if (!_automaticIndexGroups.TryGetValue(typeof(T), out AutomaticIndexGroup? group))
        {
            group = new AutomaticIndexGroup(static json => LibrarianJson.Deserialize<T>(json));
            _automaticIndexGroups.Add(typeof(T), group);
        }
        automatic = CreateAutomaticIndex<T>(property);
        automatic.Index.ReserveDocuments(_items.Count);
        foreach ((string id, string json) in _items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            automatic.Set(id, group.Deserialize(json));
        }
        _automaticIndexes.Add(key, automatic);
        group.Indexes.Add(automatic);
        return automatic;
    }

    private static AutomaticIndex CreateAutomaticIndex<T>(PropertyInfo property)
    {
        if (property.DeclaringType is { } declaring && GeneratedQueryMetadata.TryGet(declaring, property.Name, out var generated) && generated.IndexKey is { } generatedGetter)
            return new AutomaticIndex(value =>
            {
                GeneratedIndexKey key = generatedGetter(value);
                return new IndexKey(key.Kind, key.Number, key.Text);
            });
        ParameterExpression parameter = Expression.Parameter(typeof(object));
        MemberExpression value = Expression.Property(Expression.Convert(parameter, typeof(T)), property);
        // Build the scalar key directly so indexing value-type properties never boxes each document's value.
        bool text = property.PropertyType == typeof(string);
        bool boolean = property.PropertyType == typeof(bool);
        Expression kind = text
            ? Expression.Condition(Expression.Equal(value, Expression.Constant(null, typeof(string))), Expression.Constant(0), Expression.Constant(3))
            : Expression.Constant(boolean ? 1 : 2);
        Expression number = text ? Expression.Constant(0m)
            : boolean ? Expression.Condition(value, Expression.Constant(1m), Expression.Constant(0m))
            : DecimalValue(value);
        Expression<Func<int, decimal, string?, IndexKey>> construct = (keyKind, keyNumber, keyText) => new IndexKey(keyKind, keyNumber, keyText);
        NewExpression key = ((NewExpression)construct.Body).Update([kind, number, text ? value : Expression.Constant(null, typeof(string))]);
        Func<object, IndexKey?> getter = Expression.Lambda<Func<object, IndexKey?>>(Expression.Convert(key, typeof(IndexKey?)), parameter)
            .Compile(preferInterpretation: !RuntimeFeature.IsDynamicCodeSupported);
        return new AutomaticIndex(getter);
    }

    private static Expression DecimalValue(Expression value)
    {
        if (value.Type == typeof(decimal)) return value;
        // Bind conversion operators at compile time; trimming can remove operators discovered by Expression.Convert.
        Expression<Func<int, decimal>> fromInt = number => number;
        Expression<Func<long, decimal>> fromLong = number => number;
        var conversion = (UnaryExpression)(value.Type == typeof(int) ? fromInt.Body : fromLong.Body);
        return Expression.Convert(value, typeof(decimal), conversion.Method);
    }

    private void PrepareAutomaticIndexes<T>(ReadOnlySpan<IndexFilter> filters, PropertyInfo? order, CancellationToken cancellationToken = default)
    {
        List<(PropertyInfo Property, AutomaticIndex Index)>? pending = null;
        for (var i = 0; i < filters.Length + (order is null ? 0 : 1); i++)
        {
            PropertyInfo property = i < filters.Length ? filters[i].Property : order!;
            if (_automaticIndexes.ContainsKey((typeof(T), property))) continue;
            var duplicate = false;
            if (pending is not null)
                foreach ((PropertyInfo Property, AutomaticIndex Index) entry in pending) if (entry.Property == property) { duplicate = true; break; }
            if (duplicate) continue;
            (pending ??= new List<(PropertyInfo Property, AutomaticIndex Index)>()).Add((property, CreateAutomaticIndex<T>(property)));
        }
        if (pending is null) return;
        if (!_automaticIndexGroups.TryGetValue(typeof(T), out AutomaticIndexGroup? group))
        {
            group = new AutomaticIndexGroup(static json => LibrarianJson.Deserialize<T>(json));
            _automaticIndexGroups.Add(typeof(T), group);
        }
        foreach (var entry in pending) entry.Index.Index.ReserveDocuments(_items.Count);
        // All indexes needed by this cold plan share a single document-deserialization pass.
        foreach ((string id, string json) in _items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            object? value = group.Deserialize(json);
            foreach ((PropertyInfo Property, AutomaticIndex Index) entry in pending) entry.Index.Set(id, value);
        }
        foreach ((PropertyInfo Property, AutomaticIndex Index) entry in pending)
        {
            _automaticIndexes.Add((typeof(T), entry.Property), entry.Index);
            group.Indexes.Add(entry.Index);
        }
    }

    private void UpdateAutomaticIndexes(string id, string json)
    {
        foreach (AutomaticIndexGroup group in _automaticIndexGroups.Values)
        {
            object? value = group.Deserialize(json);
            foreach (AutomaticIndex index in group.Indexes) index.Set(id, value);
        }
    }

}

