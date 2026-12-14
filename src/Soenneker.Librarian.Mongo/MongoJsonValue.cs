using System;
using System.Buffers;
using System.Text.Json.Serialization.Metadata;
using Soenneker.Utils.Json;
using System.Text;
using System.Text.Json;
using MongoDB.Bson;

namespace Soenneker.Librarian.Mongo;

internal static class MongoJsonValue
{
    internal static BsonValue FromJson(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => Document(value),
        JsonValueKind.Array => ArrayValue(value),
        JsonValueKind.String => new BsonString(value.GetString()!),
        JsonValueKind.Number when value.TryGetInt64(out long number) => new BsonInt64(number),
        JsonValueKind.Number when value.TryGetDecimal(out decimal number) => new BsonDecimal128(number),
        JsonValueKind.Number => new BsonDouble(value.GetDouble()),
        JsonValueKind.True => BsonBoolean.True,
        JsonValueKind.False => BsonBoolean.False,
        _ => BsonNull.Value
    };

    private static BsonArray ArrayValue(JsonElement value)
    {
        var result = new BsonArray(value.GetArrayLength());
        foreach (JsonElement item in value.EnumerateArray()) result.Add(FromJson(item));
        return result;
    }

    private static BsonDocument Document(JsonElement value)
    {
        var document = new BsonDocument();
        foreach (JsonProperty property in value.EnumerateObject()) document[property.Name] = FromJson(property.Value);
        return document;
    }

    [ThreadStatic] private static ArrayBufferWriter<byte>? _scratch;

    internal static string ToJson(BsonValue value, bool excludeMetadata = false) =>
        ConvertValue<string>(value, excludeMetadata, null);

    internal static T ConvertValue<T>(BsonValue value, bool excludeMetadata, JsonTypeInfo<T>? contract)
    {
        // A converter may reenter this method. The active buffer must remain private until it returns.
        ArrayBufferWriter<byte> buffer = _scratch ?? new ArrayBufferWriter<byte>();
        _scratch = null;
        try
        {
            using (var writer = new Utf8JsonWriter(buffer)) Write(writer, value, excludeMetadata);
            if (contract is null) return (T)(object)Encoding.UTF8.GetString(buffer.WrittenSpan);
            return JsonUtil.Deserialize(buffer.WrittenSpan, contract)!;
        }
        finally
        {
            if (buffer.Capacity <= 65536)
            {
                buffer.Clear();
                _scratch = buffer;
            }
        }
    }

    private static void Write(Utf8JsonWriter writer, BsonValue value, bool excludeMetadata = false)
    {
        switch (value.BsonType)
        {
            case BsonType.Document:
                writer.WriteStartObject();
                foreach (BsonElement element in value.AsBsonDocument)
                {
                    if (excludeMetadata && element.Name is "_id" or "_librarianVersion") continue;
                    writer.WritePropertyName(element.Name);
                    Write(writer, element.Value);
                }
                writer.WriteEndObject();
                break;
            case BsonType.Array:
                writer.WriteStartArray();
                foreach (BsonValue item in value.AsBsonArray) Write(writer, item);
                writer.WriteEndArray();
                break;
            case BsonType.String: writer.WriteStringValue(value.AsString); break;
            case BsonType.Boolean: writer.WriteBooleanValue(value.AsBoolean); break;
            case BsonType.Int32: writer.WriteNumberValue(value.AsInt32); break;
            case BsonType.Int64: writer.WriteNumberValue(value.AsInt64); break;
            case BsonType.Double: writer.WriteNumberValue(value.AsDouble); break;
            case BsonType.Decimal128: writer.WriteNumberValue(Decimal128.ToDecimal(value.AsDecimal128)); break;
            case BsonType.Null: writer.WriteNullValue(); break;
            default: throw new NotSupportedException($"BSON {value.BsonType} is not a Librarian JSON value.");
        }
    }
}
