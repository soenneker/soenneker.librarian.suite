using System;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Soenneker.Librarian.Core.Indexes;

// Kept behind the original expression's weak key. Count executions, never individual rows.
internal sealed class ReusableQueryFunction<TDelegate> where TDelegate : Delegate
{
    private const int CompileAfter = 16;
    private Expression<TDelegate>? _expression;
    private TDelegate _function;
    private int _uses;

    internal ReusableQueryFunction(Expression<TDelegate> expression)
    {
        _function = expression.Compile(preferInterpretation: true);
        if (RuntimeFeature.IsDynamicCodeCompiled) _expression = expression;
    }

    internal TDelegate Get()
    {
        // Other readers can keep using the interpreter during compilation.
        if (Volatile.Read(ref _expression) is { } expression && Interlocked.Increment(ref _uses) == CompileAfter)
        {
            Volatile.Write(ref _function, expression.Compile());
            Volatile.Write(ref _expression, null);
        }
        return Volatile.Read(ref _function);
    }
}
