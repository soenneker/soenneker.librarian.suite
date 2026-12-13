using System;
using System.Linq.Expressions;

namespace Soenneker.Librarian.Postgres;

// Rewriting SQL expressions needs a body and parameter, not a runtime-created delegate type.
internal readonly record struct PostgresLambda(Expression Body, ParameterExpression Parameter)
{
    internal Type ReturnType => Body.Type;
}
