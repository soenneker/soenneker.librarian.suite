using System.Text.Json.Serialization.Metadata;

namespace Soenneker.Librarian.Abstractions.Serialization;

// Only explicit, immutable registrations are cached. Scalar defaults can still be superseded.
internal static class RegisteredContract<T>
{
    internal static volatile JsonTypeInfo<T>? Value;
}
