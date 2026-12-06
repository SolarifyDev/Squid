using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Squid.Core.Services.Plans;

/// <summary>
/// One spelling for equal JSON (RFC 8785 style, for hashing): object keys in ordinal order, no whitespace, numbers exactly as written, strings
/// not normalized and escaped minimally. Two documents that differ only in key order or whitespace give the same text.
/// </summary>
public static class CanonicalJson
{
    private static readonly JsonWriterOptions WriterOptions = new() { Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Of(JsonNode node)
    {
        using var stream = new MemoryStream();

        using (var writer = new Utf8JsonWriter(stream, WriterOptions)) Write(writer, node);

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void Write(Utf8JsonWriter writer, JsonNode node)
    {
        switch (node)
        {
            case null: writer.WriteNullValue(); break;
            case JsonObject obj: WriteObject(writer, obj); break;
            case JsonArray array: WriteArray(writer, array); break;
            default: node.WriteTo(writer); break;
        }
    }

    private static void WriteObject(Utf8JsonWriter writer, JsonObject obj)
    {
        writer.WriteStartObject();

        foreach (var (name, value) in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            writer.WritePropertyName(name);
            Write(writer, value);
        }

        writer.WriteEndObject();
    }

    private static void WriteArray(Utf8JsonWriter writer, JsonArray array)
    {
        writer.WriteStartArray();

        foreach (var item in array) Write(writer, item);

        writer.WriteEndArray();
    }
}
