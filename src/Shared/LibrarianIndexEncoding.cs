using System;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Soenneker.Librarian.Abstractions.Serialization;

namespace Soenneker.Librarian;

internal static class LibrarianIndexEncoding
{
    internal static string Hex(string text, string prefix = "") =>
        string.Create(checked(prefix.Length + text.Length * 4), (prefix, text), static (destination, state) =>
        {
            const string digits = "0123456789ABCDEF";
            state.prefix.AsSpan().CopyTo(destination);
            int offset = state.prefix.Length;
            if (state.text.Length >= 16)
            {
                WriteHex(state.text, destination[offset..]);
                return;
            }
            foreach (char character in state.text)
            {
                destination[offset++] = digits[character >> 12];
                destination[offset++] = digits[(character >> 8) & 15];
                destination[offset++] = digits[(character >> 4) & 15];
                destination[offset++] = digits[character & 15];
            }
        });

    // Format raw UTF-16 code units, including isolated surrogates, in ordinal big-endian order.
    private static void WriteHex(ReadOnlySpan<char> text, Span<char> destination)
    {
        Span<ushort> buffer = stackalloc ushort[256];
        ReadOnlySpan<ushort> source = MemoryMarshal.Cast<char, ushort>(text);
        while (!source.IsEmpty)
        {
            int count = Math.Min(source.Length, buffer.Length);
            if (BitConverter.IsLittleEndian)
                BinaryPrimitives.ReverseEndianness(source[..count], buffer);
            else
                source[..count].CopyTo(buffer);

            Convert.TryToHexString(MemoryMarshal.AsBytes(buffer[..count]), destination, out int written);
            destination = destination[written..];
            source = source[count..];
        }
    }

    internal static string Encode(object? value)
    {
        // Preserve the serializer fallback for enums and custom values, but avoid a JSON document for scalar keys.
        switch (value)
        {
            case null: return "0";
            case string text: return Hex(text, "3");
            case bool boolean: return boolean ? "11" : "10";
            case decimal number: return Number(number);
            case int number: return Number(number);
            case long number: return Number(number);
            case uint number: return Number(number);
            case ulong number: return Number(number);
            case short number: return Number(number);
            case ushort number: return Number(number);
            case byte number: return Number(number);
            case sbyte number: return Number(number);
        }
        JsonElement? element = LibrarianJson.Element(value);
        return element is { } scalar ? Encode(scalar) : "0";
    }

    internal static string Encode(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => "0",
        JsonValueKind.False => "10",
        JsonValueKind.True => "11",
        JsonValueKind.String => Hex(value.GetString()!, "3"),
        JsonValueKind.Number when value.TryGetDecimal(out decimal number) => Number(number),
        _ => throw new ArgumentException("Indexed values must be null, booleans, decimal-compatible numbers, or strings.")
    };

    // Persisted ordinal key: '2' followed by 10^57 + value * 10^28 in 58 decimal digits.
    // One leading unit, then 29 whole and 28 fractional zeroes.
    private const string ZeroKey = "21" + "00000000000000000000000000000" + "0000000000000000000000000000";

    private static string Number(decimal value) => value == 0 ? ZeroKey :
        string.Create(59, value, static (destination, number) =>
        {
            Span<int> bits = stackalloc int[4];
            decimal.GetBits(number, bits);
            ulong low = ((ulong)(uint)bits[1] << 32) | (uint)bits[0];
            uint high = (uint)bits[2];
            int scale = (bits[3] >> 16) & 255;
            Span<char> digits = stackalloc char[29];
            int written;
            if (high == 0)
                low.TryFormat(digits, out written, provider: CultureInfo.InvariantCulture);
            else
                (((UInt128)high << 64) | low).TryFormat(digits, out written, provider: CultureInfo.InvariantCulture);

            // Align the unscaled integer directly, leaving the remaining fractional places zero.
            int end = destination.Length - (28 - scale);
            destination[0] = '2';
            destination[end..].Fill('0');
            if (bits[3] >= 0)
            {
                destination[1] = '1';
                destination[2..(end - written)].Fill('0');
                digits[..written].CopyTo(destination[(end - written)..]);
                return;
            }

            // Ten's complement, starting at the last nonzero digit of the magnitude.
            destination[1] = '0';
            destination[2..(end - written)].Fill('9');
            int index = written - 1;
            while (digits[index] == '0')
            {
                destination[--end] = '0';
                index--;
            }
            destination[--end] = (char)('0' + 10 - (digits[index--] - '0'));
            while (index >= 0)
                destination[--end] = (char)('9' - (digits[index--] - '0'));
        });

    internal static string? Read(JsonElement document, string path)
    {
        ReadOnlySpan<char> pathSpan = path.AsSpan();
        foreach (Range segment in pathSpan.Split('.'))
        {
            if (document.ValueKind != JsonValueKind.Object || !document.TryGetProperty(pathSpan[segment], out document)) return null;
        }
        return Encode(document);
    }

    internal static void ValidatePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path[0] == '.' || path[^1] == '.' || path.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("Index paths cannot contain empty segments.", nameof(path));
    }
}
