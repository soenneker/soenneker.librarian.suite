using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Soenneker.Librarian.Abstractions.Queries;
using System.Reflection;
using System.Runtime.CompilerServices;
using Soenneker.Librarian.Abstractions.Serialization;

namespace Soenneker.Librarian.Postgres;

public sealed class PostgresProjection
{
    internal readonly List<(string Path, Type Type)> Columns = [];
    internal readonly List<PostgresScalar> Expressions = [];
    internal bool Scalar { get; private set; }
    internal Type ResultType { get; private set; } = null!;
    public Func<string?[], object?> Materialize { get; private set; } = null!;
    private PostgresLambda _selector;

    internal static PostgresProjection Create(PostgresLambda selector)
    {
        var projection = new PostgresProjection { ResultType = selector.ReturnType, _selector = selector };
        ParameterExpression? row = null;
        Expression Column(Expression value)
        {
            var scalar = PostgresScalar.Create(value, selector.Parameter);
            string path = scalar.Path ?? "";
            if (scalar.Path is not null) PostgresIndexValue.ValidatePath(path);
            Type type = Nullable.GetUnderlyingType(value.Type) ?? value.Type;
            if (!type.IsEnum && type != typeof(string) && type != typeof(bool) && type != typeof(decimal) &&
                type != typeof(int) && type != typeof(long) && type != typeof(short) && type != typeof(byte) &&
                type != typeof(uint) && type != typeof(ulong) && type != typeof(ushort) && type != typeof(sbyte) &&
                type != typeof(float) && type != typeof(double) && type != typeof(Guid) && type != typeof(DateTime) &&
                type != typeof(DateTimeOffset) && type != typeof(DateOnly) && type != typeof(TimeOnly))
                throw PostgresQueryPlan.Unsupported();
            int index = projection.Columns.Count;
            projection.Columns.Add((path, value.Type));
            projection.Expressions.Add(scalar);
            if (projection.Scalar) return value;
            row ??= Expression.Parameter(typeof(string[]), "row");
            Expression column = Expression.ArrayIndex(row, Expression.Constant(index));
            return Expression.Condition(Expression.Equal(column, Expression.Constant(null, typeof(string))),
                Expression.Default(value.Type),
                Expression.Convert(ReadTemplate.Update(null, [column, Expression.Constant(value.Type)]), value.Type));
        }

        Expression body;
        if (selector.Body is NewExpression constructor)
            body = constructor.Update(constructor.Arguments.Select(Column));
        else if (selector.Body is MemberInitExpression initializer && initializer.NewExpression.Arguments.Count == 0)
        {
            var bindings = new List<MemberBinding>();
            foreach (MemberBinding binding in initializer.Bindings)
            {
                if (binding is not MemberAssignment assignment) throw PostgresQueryPlan.Unsupported();
                bindings.Add(Expression.Bind(assignment.Member, Column(assignment.Expression)));
            }
            body = initializer.Update(initializer.NewExpression, bindings);
        }
        else
        {
            projection.Scalar = true;
            body = Column(selector.Body);
        }
        if (projection.Columns.Count == 0) throw PostgresQueryPlan.Unsupported();
        // Construction is materialization only: each leaf is fetched as a SQL column, never a full document.
        projection.Materialize = projection.Scalar
            ? values => values[0] is { } json ? Read(json, projection.ResultType) : QueryTypes.Get(projection.ResultType).Default
            : GeneratedQueryProjections.TryGet(selector.Body, projection.Columns, out var generated) ? generated
            : Expression.Lambda<Func<string?[], object?>>(Expression.Convert(body, typeof(object)), row!).Compile(preferInterpretation: true);
        return projection;
    }

    private static readonly MethodCallExpression ReadTemplate =
        (MethodCallExpression)((Expression<Func<string, Type, object?>>)((json, type) => Read(json, type))).Body;

    private static object? Read(string json, Type type) =>
        LibrarianJson.Deserialize(json, type);

    internal PostgresLambda Rewrite(PostgresLambda expression)
    {
        Expression body = new PostgresProjectionRewriter(expression.Parameter, _selector.Body).Visit(expression.Body)!;
        return new PostgresLambda(body, _selector.Parameter);
    }
}
