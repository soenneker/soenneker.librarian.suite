using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Librarian.Abstractions.Queries;

/// <summary>Executes Librarian query expressions without blocking on remote I/O.</summary>
public interface ILibrarianAsyncQueryProvider : IQueryProvider
{
    /// <summary>True when arrays and lists returned by sequence execution belong exclusively to the caller.</summary>
    /// <remarks>Providers that cache or share mutable result collections must retain the default.</remarks>
    bool ReturnsOwnedCollections => false;

    /// <summary>Executes a terminal or sequence expression with cancellation.</summary>
    /// <remarks>Remote providers await server operations. Local providers execute CPU work on the caller's thread.
    /// Cancellation does not undo an index construction or server operation already dispatched.</remarks>
    ValueTask<TResult> Execute<TResult>(Expression expression, CancellationToken cancellationToken);

    /// <summary>Executes asynchronously without cancellation, hiding the synchronous framework member.</summary>
    new ValueTask<TResult> Execute<TResult>(Expression expression) => Execute<TResult>(expression, default);
}
