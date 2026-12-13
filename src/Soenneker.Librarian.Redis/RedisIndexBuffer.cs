using System.Runtime.CompilerServices;

namespace Soenneker.Librarian.Redis;

// The single-row batch path accepts at most 32 indexes.
[InlineArray(32)]
internal struct RedisIndexBuffer
{
    private string? _first;
}
