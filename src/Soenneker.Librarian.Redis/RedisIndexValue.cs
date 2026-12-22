using System;
using System.Buffers;
using System.Text.Json;

namespace Soenneker.Librarian.Redis;

public static class RedisIndexValue
{
    private static readonly SearchValues<char> SafeCharacters =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789.-_");

    // Keep key segments readable while protecting separators, SORT patterns, and lexicographic ID bounds.
    public static string KeySegment(string text)
    {
        int first = text.AsSpan(0, text.Length).IndexOfAnyExcept(SafeCharacters);
        if (first < 0) return text;
        int escapes = 1;
        foreach (char c in text.AsSpan(first + 1))
            if (!Safe(c)) escapes++;

        return string.Create(checked(text.Length + escapes * 4), (text, first), static (destination, state) =>
        {
            const string digits = "0123456789ABCDEF";
            int offset = state.first;
            state.text.AsSpan(0, offset).CopyTo(destination);
            foreach (char c in state.text.AsSpan(state.first))
            {
                if (Safe(c))
                {
                    destination[offset++] = c;
                    continue;
                }
                destination[offset++] = '%';
                destination[offset++] = digits[c >> 12];
                destination[offset++] = digits[(c >> 8) & 15];
                destination[offset++] = digits[(c >> 4) & 15];
                destination[offset++] = digits[c & 15];
            }
        });

        static bool Safe(char c) => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_';
    }

    internal static string Hex(string text, string prefix = "") => LibrarianIndexEncoding.Hex(text, prefix);
    public static string Encode(object? value) => LibrarianIndexEncoding.Encode(value);
    public static string Encode(JsonElement value) => LibrarianIndexEncoding.Encode(value);
    internal static string? Read(JsonElement document, string path) => LibrarianIndexEncoding.Read(document, path);
    internal static void ValidatePath(string path) => LibrarianIndexEncoding.ValidatePath(path);
}
