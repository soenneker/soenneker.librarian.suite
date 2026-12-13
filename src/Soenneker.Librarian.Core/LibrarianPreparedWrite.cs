namespace Soenneker.Librarian.Core;

internal readonly record struct LibrarianPreparedWrite(string? Value, int KeyOffset, bool Unchanged = false);
