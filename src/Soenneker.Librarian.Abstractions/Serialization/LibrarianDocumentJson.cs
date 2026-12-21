using System;
using System.Text.Json;

namespace Soenneker.Librarian.Abstractions.Serialization;

/// <summary>Validates native document JSON and resolves the composite identity used by Document.</summary>
public static class LibrarianDocumentJson
{
    /// <summary>Resolves a Document.Id, or a document ID within an explicitly selected partition.</summary>
    public static (string Id, string Partition) Address(string id, string? partition = null)
    {
        SplitAddress(id, partition, out ReadOnlySpan<char> documentId, out ReadOnlySpan<char> partitionKey);
        if (documentId.Length == id.Length) return (id, partition ?? id);
        return (documentId.ToString(), partition ?? partitionKey.ToString());
    }

    private static void SplitAddress(string id, string? partition, out ReadOnlySpan<char> documentId, out ReadOnlySpan<char> partitionKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        int separator = id.LastIndexOf(':');
        documentId = id.AsSpan(separator + 1);
        partitionKey = separator < 0 ? (partition ?? id).AsSpan() : id.AsSpan(0, separator);
        if (documentId.IsWhiteSpace() || partitionKey.IsWhiteSpace() || (partition is not null && !partitionKey.SequenceEqual(partition)))
            throw new ArgumentException("The document identity does not match the selected partition.", nameof(id));
    }

    /// <summary>Returns the composite identity of a serialized Document.</summary>
    public static string Id(JsonElement document)
    {
        string id = document.GetProperty("id"u8).GetString()!;
        string partition = document.GetProperty("partitionKey"u8).GetString()!;
        return id == partition ? id : partition + ":" + id;
    }

    /// <summary>Requires top-level DocumentId (id) and PartitionKey fields matching the requested identity.</summary>
    public static JsonElement Parse(string id, string json, string? partition = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        JsonElement root = JsonElement.Parse(json);
        Validate(id, root, partition);
        return root;
    }

    /// <summary>Validates native document JSON without retaining a copy of its parsed contents.</summary>
    public static void Validate(string id, string json, string? partition = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        using JsonDocument parsed = JsonDocument.Parse(json);
        Validate(id, parsed.RootElement, partition);
    }

    private static void Validate(string id, JsonElement root, string? partition)
    {
        SplitAddress(id, partition, out ReadOnlySpan<char> documentId, out ReadOnlySpan<char> partitionKey);
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("id"u8, out JsonElement actualId) ||
            actualId.ValueKind != JsonValueKind.String || !actualId.ValueEquals(documentId) ||
            !root.TryGetProperty("partitionKey"u8, out JsonElement actualPartition) ||
            actualPartition.ValueKind != JsonValueKind.String || !actualPartition.ValueEquals(partitionKey))
            throw new ArgumentException("Native providers require Document JSON with id and partitionKey matching Document.Id and the selected partition.", "json");
        foreach (JsonProperty property in root.EnumerateObject())
            if (property.NameEquals("_id"u8) || property.NameEquals("_librarianVersion"u8) || property.NameEquals("_etag"u8) ||
                property.NameEquals("_rid"u8) || property.NameEquals("_self"u8) || property.NameEquals("_attachments"u8) || property.NameEquals("_ts"u8))
                throw new ArgumentException($"'{property.Name}' is reserved for provider metadata.", "json");
    }
}
