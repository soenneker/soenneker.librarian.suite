using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Soenneker.Librarian.Abstractions.Queries;

namespace Soenneker.Librarian.Core.Indexes;

// Explicit Enumerable dispatch avoids EnumerableQuery's runtime generic rebinding.
internal sealed class LocalQueryExecutor(Func<Expression, IEnumerable<object?>?> source)
{
    private static readonly ConditionalWeakTable<LambdaExpression, ReusableQueryFunction<Func<object?, int, object?>>> Functions = new();

    internal object? Execute(Expression expression)
    {
        object? result = Evaluate(expression);
        if (result is IEnumerable<object?> sequence && expression.Type.IsGenericType &&
            expression.Type.GetGenericTypeDefinition() is var definition &&
            (definition == typeof(IQueryable<>) || definition == typeof(IOrderedQueryable<>)))
            return QueryTypes.Get(expression.Type.GetGenericArguments()[0]).CastSequence(sequence);
        if (expression is ConstantExpression { Value: IQueryable query } && result is IEnumerable<object?> root)
            return QueryTypes.Get(query.ElementType).CastSequence(root);
        return result;
    }

    private object? Evaluate(Expression expression)
    {
        if (source(expression) is { } values) return values;
        if (expression is ConstantExpression constant)
            return constant.Value is IEnumerable items && constant.Value is not string ? items.Cast<object?>() : constant.Value;
        if (expression is not MethodCallExpression call || call.Method.DeclaringType != typeof(Queryable))
            throw new NotSupportedException("The local query operator is not supported by the AOT query executor.");
        var input = (IEnumerable<object?>)Evaluate(call.Arguments[0])!;
        string name = call.Method.Name;
        LambdaExpression? lambda = call.Arguments.Count > 1 && call.Arguments[1] is UnaryExpression { Operand: LambdaExpression quoted } ? quoted : null;
        Func<object?, int, object?>? function = lambda is null ? null : Function(lambda);
        switch (name)
        {
            case nameof(Queryable.Where): return input.Where(IndexedPredicate(function!));
            case nameof(Queryable.Select): return input.Select(function!);
            case nameof(Queryable.Skip): return input.Skip((int)Value(call.Arguments[1])!);
            case nameof(Queryable.Take): return input.Take((int)Value(call.Arguments[1])!);
            case nameof(Queryable.Reverse): return input.Reverse();
            case nameof(Queryable.SequenceEqual):
                if (call.Arguments.Count != 2) throw Unsupported(name);
                return input.SequenceEqual((IEnumerable<object?>)Evaluate(call.Arguments[1])!, new QueryTypeEqualityComparer(QueryTypes.Get(call.Method.GetGenericArguments()[0])));
            case nameof(Queryable.Concat): return input.Concat((IEnumerable<object?>)Evaluate(call.Arguments[1])!);
            case nameof(Queryable.Cast):
                return input.Select(QueryTypes.Get(call.Method.GetGenericArguments()[0]).Cast);
            case nameof(Queryable.OfType): return input.Where(call.Method.GetGenericArguments()[0].IsInstanceOfType);
            case nameof(Queryable.Distinct):
                if (call.Arguments.Count != 1) throw Unsupported(name);
                return input.Distinct(new QueryTypeEqualityComparer(QueryTypes.Get(call.Method.GetGenericArguments()[0])));
            case nameof(Queryable.OrderBy):
            case nameof(Queryable.OrderByDescending):
            case nameof(Queryable.ThenBy):
            case nameof(Queryable.ThenByDescending):
                if (call.Arguments.Count != 2) throw Unsupported(name);
                Comparer<object?> comparer = Comparer<object?>.Create(QueryTypes.Get(lambda!.ReturnType).Compare);
                Func<object?, object?> key = Selector(function!);
                return name switch
                {
                    nameof(Queryable.OrderBy) => input.OrderBy(key, comparer),
                    nameof(Queryable.OrderByDescending) => input.OrderByDescending(key, comparer),
                    nameof(Queryable.ThenBy) => ((IOrderedEnumerable<object?>)input).ThenBy(key, comparer),
                    _ => ((IOrderedEnumerable<object?>)input).ThenByDescending(key, comparer)
                };
            case nameof(Queryable.Count): return function is null ? input.Count() : input.Count(Predicate(function));
            case nameof(Queryable.LongCount): return function is null ? input.LongCount() : input.LongCount(Predicate(function));
            case nameof(Queryable.Any): return function is null ? input.Any() : input.Any(Predicate(function));
            case nameof(Queryable.All): return input.All(Predicate(function!));
            case nameof(Queryable.Contains):
                if (call.Arguments.Count != 2) throw Unsupported(name);
                object? match = Value(call.Arguments[1]);
                using (var items = input.GetEnumerator())
                {
                    if (!items.MoveNext()) return false;
                    var equality = QueryTypes.Get(call.Method.GetGenericArguments()[0]).Equal;
                    do
                    {
                        if (equality(items.Current, match)) return true;
                    } while (items.MoveNext());
                    return false;
                }
            case nameof(Queryable.First):
            case nameof(Queryable.Single):
            case nameof(Queryable.Last):
            case nameof(Queryable.FirstOrDefault):
            case nameof(Queryable.SingleOrDefault):
            case nameof(Queryable.LastOrDefault):
                if (function is not null) input = input.Where(Predicate(function));
                object? fallback = call.Arguments.Count > (function is null ? 1 : 2)
                    ? Value(call.Arguments[^1]) : QueryTypes.Get(call.Type).Default;
                return name switch
                {
                    nameof(Queryable.First) => input.First(),
                    nameof(Queryable.Single) => input.Single(),
                    nameof(Queryable.Last) => input.Last(),
                    nameof(Queryable.FirstOrDefault) => input.FirstOrDefault(fallback),
                    nameof(Queryable.SingleOrDefault) => input.SingleOrDefault(fallback),
                    _ => input.LastOrDefault(fallback)
                };
            case nameof(Queryable.Sum):
            case nameof(Queryable.Average):
            case nameof(Queryable.Min):
            case nameof(Queryable.Max):
                if (call.Arguments.Count > 1 && function is null) throw Unsupported(name);
                if (function is not null) input = input.Select(Selector(function));
                return Aggregate(input, name, lambda?.ReturnType ?? call.Arguments[0].Type.GetGenericArguments()[0]);
            default: throw Unsupported(name);
        }
    }

    // Build adapters only for the operator that needs them. Non-lambda nodes avoid closures.
    private static Func<object?, bool> Predicate(Func<object?, int, object?> function) =>
        value => (bool)function(value, 0)!;

    private static Func<object?, int, bool> IndexedPredicate(Func<object?, int, object?> function) =>
        (value, index) => (bool)function(value, index)!;

    private static Func<object?, object?> Selector(Func<object?, int, object?> function) =>
        value => function(value, 0);

    private static object? Aggregate(IEnumerable<object?> input, string name, Type valueType)
    {
        Type type = Nullable.GetUnderlyingType(valueType) ?? valueType;
        bool nullable = Nullable.GetUnderlyingType(valueType) is not null;
        if (name is nameof(Queryable.Min) or nameof(Queryable.Max))
        {
            object? result = null;
            Comparison<object?> compare = QueryTypes.Get(valueType).Compare;
            foreach (object? value in input)
                if (value is not null && (result is null || (name == nameof(Queryable.Min) ? compare(value, result) < 0 : compare(value, result) > 0))) result = value;
            return result ?? (nullable || !valueType.IsValueType ? null : throw new InvalidOperationException("Sequence contains no elements"));
        }
        // Dispatch numeric overloads statically so overflow, floating-point and nullable behavior follow Enumerable.
        if (type == typeof(int))
        {
            IEnumerable<int?> values = input.Select(value => (int?)value);
            if (name == nameof(Queryable.Sum)) return values.Sum();
            double? average = values.Average();
            return average ?? (nullable ? null : throw new InvalidOperationException("Sequence contains no elements"));
        }
        if (type == typeof(long))
        {
            IEnumerable<long?> values = input.Select(value => (long?)value);
            if (name == nameof(Queryable.Sum)) return values.Sum();
            double? average = values.Average();
            return average ?? (nullable ? null : throw new InvalidOperationException("Sequence contains no elements"));
        }
        if (type == typeof(float))
        {
            IEnumerable<float?> values = input.Select(value => (float?)value);
            if (name == nameof(Queryable.Sum)) return values.Sum();
            float? average = values.Average();
            return average ?? (nullable ? null : throw new InvalidOperationException("Sequence contains no elements"));
        }
        if (type == typeof(double))
        {
            IEnumerable<double?> values = input.Select(value => (double?)value);
            if (name == nameof(Queryable.Sum)) return values.Sum();
            double? average = values.Average();
            return average ?? (nullable ? null : throw new InvalidOperationException("Sequence contains no elements"));
        }
        if (type == typeof(decimal))
        {
            IEnumerable<decimal?> values = input.Select(value => (decimal?)value);
            if (name == nameof(Queryable.Sum)) return values.Sum();
            decimal? average = values.Average();
            return average ?? (nullable ? null : throw new InvalidOperationException("Sequence contains no elements"));
        }
        throw Unsupported(name);
    }

    private static Func<object?, int, object?> Function(LambdaExpression lambda) =>
        GeneratedQueryFunctions.TryGet(lambda, out var function) ? function : Functions.GetValue(lambda, static expression => Compile(expression)).Get();

    private static ReusableQueryFunction<Func<object?, int, object?>> Compile(LambdaExpression lambda)
    {
        if (lambda.Parameters.Count is < 1 or > 2) throw Unsupported("lambda");
        ParameterExpression value = Expression.Parameter(typeof(object));
        ParameterExpression index = Expression.Parameter(typeof(int));
        Expression body = new LocalExpressionReplacement(lambda.Parameters[0], Expression.Convert(value, lambda.Parameters[0].Type)).Visit(lambda.Body)!;
        if (lambda.Parameters.Count == 2) body = new LocalExpressionReplacement(lambda.Parameters[1], index).Visit(body)!;
        body = QueryExpression.Prepare(body);
        // The untyped dispatcher only reads predicate results. Reuse boxed booleans.
        Expression result = body.Type == typeof(bool)
            ? Expression.Condition(body, Expression.Constant(true, typeof(object)), Expression.Constant(false, typeof(object)))
            : Expression.Convert(body, typeof(object));
        return new ReusableQueryFunction<Func<object?, int, object?>>(Expression.Lambda<Func<object?, int, object?>>(result, value, index));
    }

    private static object? Value(Expression expression) => expression is ConstantExpression constant ? constant.Value : Expression.Lambda<Func<object?>>(Expression.Convert(expression, typeof(object))).Compile(preferInterpretation: true)();
    private static NotSupportedException Unsupported(string name) => new($"Local query operator {name} is not supported. Use AsEnumerable() for additional client-side LINQ operations.");
}
