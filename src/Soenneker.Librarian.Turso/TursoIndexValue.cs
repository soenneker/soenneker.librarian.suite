using System;
using System.Text.Json;

namespace Soenneker.Librarian.Turso;

internal static class TursoIndexValue
{
    internal static string Hex(string text, string prefix = "") => LibrarianIndexEncoding.Hex(text, prefix);
    internal static string Encode(object? value) => LibrarianIndexEncoding.Encode(value);
    internal static string Encode(JsonElement value) => LibrarianIndexEncoding.Encode(value);
    internal static string? Read(JsonElement document, string path) => LibrarianIndexEncoding.Read(document, path);
    internal static void ValidatePath(string path) => LibrarianIndexEncoding.ValidatePath(path);
}
