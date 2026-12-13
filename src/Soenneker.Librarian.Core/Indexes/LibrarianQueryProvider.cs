using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.ValueTask;
using Soenneker.Librarian.Abstractions.Queries;

namespace Soenneker.Librarian.Core.Indexes;

internal sealed class LibrarianQueryProvider<T>(LibrarianContainer container) : ILibrarianAsyncQueryProvider, ILibrarianSyncQueryProvider, ILibrarianSequenceProvider
{
    public IEnumerable<TElement> ExecuteSequence<TElement>(Expression expression)
    {
        if (typeof(TElement) == typeof(T))
        {
            var plan = QueryPlan.Create(expression, this);
            if (plan?.Prefix == expression)
                return plan.ResidualPredicate is not null
                    ? (IEnumerable<TElement>)container.QuerySourceSync<T>(plan)
                    : (IEnumerable<TElement>)container.QuerySnapshotSync<T>(plan);
            if (expression is ConstantExpression { Value: IQueryable query } && query.Provider == this)
                return (IEnumerable<TElement>)container.QuerySourceSync<T>(null);
        }
        if (expression is MethodCallExpression call && call.Method.DeclaringType == typeof(Queryable))
        {
            string method = call.Method.Name;
            if (method is nameof(Queryable.Take) or nameof(Queryable.Skip) && call.Arguments[1] is ConstantExpression { Value: int amount })
            {
                // Take(0) need not build an index or capture a scan snapshot.
                if (method == nameof(Queryable.Take) && amount <= 0)
                {
                    container.CheckQueryLifetime();
                    return Array.Empty<TElement>();
                }
                if (TryProjectedPage<TElement>(call, out IEnumerable<TElement>? projectedPage)) return projectedPage!;
                // A trailing Take can bound document loading before Select without changing selector evaluation.
                if (method == nameof(Queryable.Take)
                    && call.Arguments[0] is MethodCallExpression projection && projection.Method.DeclaringType == typeof(Queryable)
                    && projection.Method.Name == nameof(Queryable.Select)
                    && projection.Arguments[1] is UnaryExpression { Operand: Expression<Func<T, TElement>> project })
                {
                    var page = QueryPlan.Create(projection.Arguments[0], this);
                    if (page?.Prefix == projection.Arguments[0] && page.ResidualPredicate is null)
                    {
                        page.Take = Math.Min(page.Take, amount);
                        return container.QuerySnapshotSync<T>(page).Select(QueryFunction<T, TElement>.Get(project));
                    }
                }
                IEnumerable<TElement> source = ExecuteSequence<TElement>(call.Arguments[0]);
                return method == nameof(Queryable.Take) ? source.Take(amount) : source.Skip(amount);
            }
            if (method == nameof(Queryable.Where) && call.Arguments[1] is UnaryExpression { Operand: Expression<Func<TElement, bool>> predicate })
                return SequenceSource<TElement>(call.Arguments[0]).Where(QueryFunction<TElement, bool>.Get(predicate));
            if (method == nameof(Queryable.Select) && call.Arguments[1] is UnaryExpression { Operand: Expression<Func<T, TElement>> selector })
                return SequenceSource<T>(call.Arguments[0]).Select(QueryFunction<T, TElement>.Get(selector));
        }
        return ExecuteSync<IEnumerable<TElement>>(expression);
    }

    private IEnumerable<TElement> SequenceSource<TElement>(Expression expression)
    {
        if (typeof(TElement) == typeof(T))
        {
            var plan = QueryPlan.Create(expression, this);
            if (plan?.Prefix == expression) return (IEnumerable<TElement>)container.QuerySourceSync<T>(plan);
        }
        return ExecuteSequence<TElement>(expression);
    }

    private bool TryProjectedPage<TElement>(MethodCallExpression expression, out IEnumerable<TElement>? result)
    {
        result = null;
        if (ProjectedPlan(expression, out var lambda) is not { } plan || lambda is not Expression<Func<T, TElement>> selector)
            return false;
        result = container.QuerySnapshotSync<T>(plan).Select(QueryFunction<T, TElement>.Get(selector));
        return true;
    }

    private QueryPlan? ProjectedPlan(Expression expression, out LambdaExpression? selector)
    {
        selector = null;
        Expression source = expression;
        var count = 0;
        while (source is MethodCallExpression call && call.Method.DeclaringType == typeof(Queryable)
               && call.Method.Name is nameof(Queryable.Skip) or nameof(Queryable.Take)
               && call.Arguments[1] is ConstantExpression { Value: int })
        {
            count++;
            source = call.Arguments[0];
        }
        if (source is not MethodCallExpression projection || projection.Method.DeclaringType != typeof(Queryable)
            || projection.Method.Name != nameof(Queryable.Select)
            || projection.Arguments[1] is not UnaryExpression { Operand: LambdaExpression projectionSelector }
            || projectionSelector.Parameters.Count != 1 || projectionSelector.Parameters[0].Type != typeof(T) ||
            QueryPlan.GetProperty(projectionSelector.Body, projectionSelector.Parameters[0]) is null) return null;
        var plan = QueryPlan.Create(projection.Arguments[0], this);
        if (plan is null || plan.ResidualPredicate is not null || plan.Prefix != projection.Arguments[0]) return null;
        // Only side-effect-free auto-property projections may move across Skip.
        InlineBuffer<MethodCallExpression> buffer = default;
        Span<MethodCallExpression> paging = count <= 8 ? buffer : new MethodCallExpression[count];
        source = expression;
        for (int i = count - 1; i >= 0; i--)
        {
            paging[i] = (MethodCallExpression)source;
            source = paging[i].Arguments[0];
        }
        for (var i = 0; i < count; i++)
        {
            MethodCallExpression page = paging[i];
            plan.ApplyPage(page.Method.Name, (int)((ConstantExpression)page.Arguments[1]).Value!);
        }
        selector = projectionSelector;
        return plan;
    }

    bool ILibrarianAsyncQueryProvider.ReturnsOwnedCollections => true;

    public IQueryable CreateQuery(Expression expression)
    {
        return QueryTypes.CreateQuery(this, expression);
    }

    public IQueryable<TElement> CreateQuery<TElement>(Expression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (!typeof(IQueryable<TElement>).IsAssignableFrom(expression.Type))
            throw new ArgumentException("Expression must represent a queryable sequence of the requested type.", nameof(expression));
        return new LibrarianQueryable<TElement>(this, expression);
    }
    object? IQueryProvider.Execute(Expression expression) => ExecuteSync(expression);
    TResult IQueryProvider.Execute<TResult>(Expression expression) => ExecuteSync<TResult>(expression);

    public object? ExecuteSync(Expression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (TryElement(expression, out object? element)) return element;
        if (TryCount(expression, out object? count)) return count;
        expression = NormalizeTerminal(NormalizeProjectedCount(expression));
        return ExecuteLocal(expression);
    }

    public TResult ExecuteSync<TResult>(Expression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (TryElement(expression, out object? element)) return (TResult)element!;
        if (TryCount(expression, out object? count)) return (TResult)count!;
        expression = NormalizeTerminal(NormalizeProjectedCount(expression));
        if (typeof(TResult) == typeof(IEnumerable<T>))
        {
            var plan = QueryPlan.Create(expression, this);
            if (plan?.Prefix == expression)
                return plan.ResidualPredicate is not null
                    ? (TResult)container.QuerySourceSync<T>(plan)
                    : (TResult)container.QuerySnapshotSync<T>(plan);
        }
        return (TResult)ExecuteLocal(expression)!;
    }

    public async ValueTask<TResult> Execute<TResult>(Expression expression, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ElementPlan(expression) is { } elementPlan)
        {
            var items = await container.QuerySnapshot<T>(elementPlan, cancellationToken).NoSync();
            cancellationToken.ThrowIfCancellationRequested();
            return (TResult)(object?)Element(items, ((MethodCallExpression)expression).Method.Name)!;
        }
        if (CountPlan(expression) is { } countPlan)
        {
            await container.QuerySnapshot<T>(countPlan, cancellationToken).NoSync();
            string method = ((MethodCallExpression)expression).Method.Name;
            object count = method switch { nameof(Queryable.Any) => countPlan.Count != 0, nameof(Queryable.LongCount) => (long)countPlan.Count, _ => countPlan.Count };
            return (TResult)count;
        }
        expression = NormalizeProjectedPaging(NormalizeTerminal(NormalizeProjectedCount(expression)));
        var plan = QueryPlan.Create(expression, this);
        if (typeof(TResult) == typeof(IEnumerable<T>) && plan?.Prefix == expression && plan.ResidualPredicate is null)
            return (TResult)await container.QuerySnapshot<T>(plan, cancellationToken).NoSync();
        IEnumerable<T> source = await container.QuerySource<T>(plan, cancellationToken).NoSync();
        cancellationToken.ThrowIfCancellationRequested();
        IEnumerable<T>? unfiltered = plan is not null && NeedsUnfilteredSource(expression, plan.Prefix)
            ? await container.QuerySource<T>(null, cancellationToken).NoSync() : source;
        return (TResult)LocalExecutor(plan, source, cancellationToken, unfiltered).Execute(expression)!;
    }

    private bool NeedsUnfilteredSource(Expression expression, Expression? prefix)
    {
        if (expression == prefix) return false;
        if (expression is ConstantExpression { Value: IQueryable query }) return query.Provider == this;
        return expression is MethodCallExpression call && call.Arguments.Any(argument => NeedsUnfilteredSource(argument, prefix));
    }

    private static Expression NormalizeProjectedPaging(Expression expression) => NormalizeProjection(expression, removeProjection: false);

    // Count and Any do not need a selected scalar. Push their paging to the indexed source,
    // while leaving arbitrary projections and predicate overloads on the ordinary path.
    private static Expression NormalizeProjectedCount(Expression expression)
    {
        if (expression is not MethodCallExpression terminal || terminal.Method.DeclaringType != typeof(Queryable) ||
            terminal.Method.Name is not (nameof(Queryable.Count) or nameof(Queryable.LongCount) or nameof(Queryable.Any)) || terminal.Arguments.Count != 1)
            return expression;
        Expression source = NormalizeProjection(terminal.Arguments[0], removeProjection: true);
        return source == terminal.Arguments[0] ? expression : Call(terminal.Method.Name, source);
    }

    private static Expression NormalizeProjection(Expression expression, bool removeProjection)
    {
        int pageCount = 0;
        Expression source = expression;
        while (source is MethodCallExpression page && page.Method.DeclaringType == typeof(Queryable) &&
            page.Method.Name is nameof(Queryable.Skip) or nameof(Queryable.Take) && page.Arguments[1] is ConstantExpression { Value: int })
        {
            pageCount++;
            source = page.Arguments[0];
        }
        if (source is not MethodCallExpression projection || projection.Method.DeclaringType != typeof(Queryable) ||
            projection.Method.Name != nameof(Queryable.Select) || projection.Method.GetGenericArguments()[0] != typeof(T) ||
            projection.Arguments[1] is not UnaryExpression { Operand: LambdaExpression selector } ||
            selector.Parameters.Count != 1 || QueryPlan.GetProperty(selector.Body, selector.Parameters[0]) is null)
            return expression;
        if (pageCount == 0) return removeProjection ? projection.Arguments[0] : expression;
        InlineBuffer<MethodCallExpression> buffer = default;
        Span<MethodCallExpression> pages = pageCount <= 8 ? buffer : new MethodCallExpression[pageCount];
        source = expression;
        for (int i = pageCount - 1; i >= 0; i--)
        {
            pages[i] = (MethodCallExpression)source;
            source = pages[i].Arguments[0];
        }
        source = projection.Arguments[0];
        for (int i = 0; i < pageCount; i++)
            source = Call(pages[i].Method.Name, source, pages[i].Arguments[1]);
        return removeProjection ? source : projection.Update(null, [source, projection.Arguments[1]]);
    }

    // Cache only the fixed operator templates. Every call binds its own source and arguments.
    private static readonly ConcurrentDictionary<string, MethodCallExpression> Templates = new(StringComparer.Ordinal);

    private static MethodCallExpression Call(string name, params Expression[] arguments) =>
        Templates.GetOrAdd(name, static method => CreateTemplate(method)).Update(null, arguments);

    private static MethodCallExpression CreateTemplate(string name)
    {
        Expression<Func<IQueryable<T>, object?>> template = name switch
        {
            nameof(Queryable.Skip) => query => query.Skip(0),
            nameof(Queryable.Take) => query => query.Take(0),
            nameof(Queryable.Where) => query => query.Where(item => true),
            nameof(Queryable.Count) => query => query.Count(),
            nameof(Queryable.LongCount) => query => query.LongCount(),
            nameof(Queryable.Any) => query => query.Any(),
            nameof(Queryable.First) => query => query.First(),
            nameof(Queryable.FirstOrDefault) => query => query.FirstOrDefault(),
            nameof(Queryable.Single) => query => query.Single(),
            nameof(Queryable.SingleOrDefault) => query => query.SingleOrDefault(),
            _ => throw new NotSupportedException(name)
        };
        Expression body = template.Body is UnaryExpression conversion ? conversion.Operand : template.Body;
        return (MethodCallExpression)body;
    }

    private static Expression NormalizeTerminal(Expression expression)
    {
        if (expression is not MethodCallExpression call || call.Method.DeclaringType != typeof(Queryable)
            || call.Method.Name is not (nameof(Queryable.First) or nameof(Queryable.FirstOrDefault) or nameof(Queryable.Single) or nameof(Queryable.SingleOrDefault))
            || call.Method.GetGenericArguments()[0] != typeof(T) || call.Arguments.Count > 2) return expression;
        Expression source = call.Arguments[0];
        if (call.Arguments.Count == 2)
        {
            if (call.Arguments[1] is not UnaryExpression { Operand: LambdaExpression }) return expression;
            source = Call(nameof(Queryable.Where), source, call.Arguments[1]);
        }
        int limit = call.Method.Name is nameof(Queryable.Single) or nameof(Queryable.SingleOrDefault) ? 2 : 1;
        source = Call(nameof(Queryable.Take), source, Expression.Constant(limit));
        return Call(call.Method.Name, source);
    }

    private bool TryElement(Expression expression, out object? result)
    {
        if (ElementPlan(expression) is not { } plan)
        {
            result = null;
            return false;
        }
        result = Element(container.QuerySnapshotSync<T>(plan), ((MethodCallExpression)expression).Method.Name);
        return true;
    }

    private QueryPlan? ElementPlan(Expression expression)
    {
        if (expression is not MethodCallExpression call || call.Method.DeclaringType != typeof(Queryable)
            || call.Method.Name is not (nameof(Queryable.First) or nameof(Queryable.FirstOrDefault) or nameof(Queryable.Single) or nameof(Queryable.SingleOrDefault))
            || call.Method.GetGenericArguments()[0] != typeof(T) || call.Arguments.Count > 2) return null;
        Expression source = call.Arguments[0];
        QueryPlan? plan;
        if (call.Arguments.Count == 2)
        {
            if (call.Arguments[1] is not UnaryExpression { Operand: LambdaExpression predicate }) return null;
            plan = QueryPlan.CreatePredicate(source, predicate, this);
        }
        else plan = QueryPlan.Create(source, this);
        if (plan is null || plan.ResidualPredicate is not null || plan.Prefix != source) return null;
        bool single = call.Method.Name is nameof(Queryable.Single) or nameof(Queryable.SingleOrDefault);
        plan.Take = Math.Min(plan.Take, single ? 2 : 1);
        return plan;
    }

    private static T? Element(IReadOnlyList<T> items, string method)
    {
        if (items.Count > 1 && method is nameof(Queryable.Single) or nameof(Queryable.SingleOrDefault))
            throw new InvalidOperationException("Sequence contains more than one element");
        if (items.Count != 0) return items[0];
        if (method is nameof(Queryable.First) or nameof(Queryable.Single))
            throw new InvalidOperationException("Sequence contains no elements");
        return default;
    }

    private QueryPlan? CountPlan(Expression expression)
    {
        if (expression is not MethodCallExpression call || call.Method.DeclaringType != typeof(Queryable)
            || call.Method.Name is not (nameof(Queryable.Count) or nameof(Queryable.Any) or nameof(Queryable.LongCount))) return null;
        Expression source = call.Arguments[0];
        // Count the indexed page directly, without rebuilding the expression tree for the source type.
        QueryPlan? plan = call.Arguments.Count == 1 ? ProjectedPlan(source, out _) : null;
        if (plan is null)
        {
            if (call.Method.GetGenericArguments()[0] != typeof(T)) return null;
            plan = call.Arguments.Count == 2 && call.Arguments[1] is UnaryExpression { Operand: LambdaExpression predicate }
                ? QueryPlan.CreatePredicate(source, predicate, this) : QueryPlan.Create(source, this);
            if (plan is null || plan.ResidualPredicate is not null || plan.Prefix != source) return null;
        }
        plan.CountOnly = true;
        if (call.Method.Name == nameof(Queryable.Any)) plan.Take = Math.Min(plan.Take, 1);
        return plan;
    }

    private bool TryCount(Expression expression, out object? result)
    {
        result = null;
        if (CountPlan(expression) is not { } plan) return false;
        container.QuerySnapshotSync<T>(plan);
        result = ((MethodCallExpression)expression).Method.Name switch
        {
            nameof(Queryable.Any) => (object)(plan.Count != 0),
            nameof(Queryable.LongCount) => (long)plan.Count,
            _ => plan.Count
        };
        return true;
    }
    private object? ExecuteLocal(Expression expression)
    {
        var plan = QueryPlan.Create(expression, this);
        IEnumerable<T> source = container.QuerySourceSync<T>(plan);
        return LocalExecutor(plan, source).Execute(expression);
    }

    private LocalQueryExecutor LocalExecutor(QueryPlan? plan, IEnumerable<T> source, CancellationToken token = default, IEnumerable<T>? unfiltered = null) => new(node =>
    {
        if (node == plan?.Prefix) return source.Cast<object?>();
        if (node is ConstantExpression { Value: IQueryable query } && query.Provider == this)
            return (unfiltered ?? (plan is null ? source : container.QuerySourceSync<T>(null, token))).Cast<object?>();
        return null;
    });

}
