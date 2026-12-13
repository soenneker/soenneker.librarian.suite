using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Text.Json.Serialization.Metadata;
using Soenneker.Utils.Json;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.ValueTask;
using Soenneker.Librarian.Abstractions.Queries;
using Soenneker.Librarian.Abstractions.Serialization;
using StackExchange.Redis;

namespace Soenneker.Librarian.Redis;

public sealed class RedisQueryProvider<T>(RedisLibrarianContainer container) : ILibrarianAsyncQueryProvider
{
    bool ILibrarianAsyncQueryProvider.ReturnsOwnedCollections => true;

    public IQueryable CreateQuery(Expression expression)
    {
        return QueryTypes.CreateQuery(this, expression);
    }
    public IQueryable<TElement> CreateQuery<TElement>(Expression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (!typeof(IQueryable<TElement>).IsAssignableFrom(expression.Type)) throw new ArgumentException("Invalid query element type.", nameof(expression));
        return new LibrarianQueryable<TElement>(this, expression);
    }
    object? IQueryProvider.Execute(Expression expression) => throw new NotSupportedException("Synchronous query execution is not supported by this provider. Use Librarian asynchronous query operations.");
    TResult IQueryProvider.Execute<TResult>(Expression expression) => throw new NotSupportedException("Synchronous query execution is not supported by this provider. Use Librarian asynchronous query operations.");

    public async ValueTask<TResult> Execute<TResult>(Expression expression, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var plan = RedisQueryPlan.Create(expression, this);
        RedisResult result = await container.ExecuteQuery(plan, cancellationToken).NoSync();
        cancellationToken.ThrowIfCancellationRequested();
        if (plan.Terminal == nameof(Queryable.Count)) return (TResult)(object)checked((int)(long)result);
        if (plan.Terminal == nameof(Queryable.LongCount)) return (TResult)(object)(long)result;
        if (plan.Terminal == nameof(Queryable.Any)) return (TResult)(object)((long)result != 0);
        if (plan.Terminal == nameof(Queryable.All)) return (TResult)(object)((long)result == 0);
        RedisResult[] documents = (RedisResult[]?)result ?? [];
        Type elementType = plan.Projection?.ResultType ?? typeof(T);
        QueryType resultType = QueryTypes.Get(elementType);
        IList items;
        if (plan.Projection is null)
        {
            var rows = new List<T>(documents.Length);
            if (documents.Length != 0)
            {
                var contract = (JsonTypeInfo<T>)LibrarianJson.Contract(typeof(T));
                foreach (RedisResult document in documents)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    rows.Add(JsonUtil.Deserialize(((byte[]?)document).AsSpan(), contract)!);
                }
            }
            items = rows;
        }
        else
        {
            items = resultType.CreateList();
            foreach (RedisResult document in documents)
            {
                cancellationToken.ThrowIfCancellationRequested();
                items.Add(plan.Projection.FromUtf8((byte[]?)document));
            }
        }
        if (plan.Terminal is null) return (TResult)items;
        if (plan.Terminal is nameof(Queryable.Single) or nameof(Queryable.SingleOrDefault) && items.Count > 1)
            throw new InvalidOperationException("Sequence contains more than one element");
        if (items.Count > 0) return (TResult)items[0]!;
        if (plan.Terminal is nameof(Queryable.First) or nameof(Queryable.Single)) throw new InvalidOperationException("Sequence contains no elements");
        return (TResult)resultType.Default!;
    }
}
