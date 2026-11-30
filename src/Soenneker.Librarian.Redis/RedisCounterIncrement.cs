namespace Soenneker.Librarian.Redis;

/// <summary>Increments a signed 32-bit slot in a namespaced counter string. Redis stores each slot in big-endian order.</summary>
public readonly record struct RedisCounterIncrement(string Name, int Slot, int Amount, long ExpiresAtUnixMilliseconds);
