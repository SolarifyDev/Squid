using System.Text.Json.Nodes;

namespace Squid.Api.OpenApi;

/// <summary>
/// A value of a flattened schema to start editing from: an enum's first value, a declared default, an object of its writable properties' examples,
/// an empty array, and a neutral value of each primitive type (an empty string, a zero id or number, false). Null for a schema that says nothing.
/// </summary>
public static class OpenApiSchemaExample
{
    public static JsonNode Of(JsonNode schema)
    {
        if (schema is not JsonObject s || s[OpenApiSchemaFlattener.TruncatedExtension] != null) return null;

        if (s["enum"] is JsonArray { Count: > 0 } values) return values[0]?.DeepClone();

        if (s["default"] is { } declared) return declared.DeepClone();

        return TypeOf(s) switch
        {
            "object" => ObjectOf(s["properties"] as JsonObject),
            "array" => new JsonArray(),
            "string" => StringOf(s["format"]?.GetValue<string>()),
            "integer" or "number" => 0,
            "boolean" => false,
            _ => null
        };
    }

    private static string TypeOf(JsonObject schema) => schema["type"]?.GetValue<string>() ?? (schema["properties"] != null ? "object" : null);

    private static JsonObject ObjectOf(JsonObject properties) => properties == null ? new JsonObject() : new JsonObject(properties.Where(p => p.Value?["readOnly"]?.GetValue<bool>() != true).Select(p => KeyValuePair.Create(p.Key, Of(p.Value))));

    private static JsonNode StringOf(string format) => format switch
    {
        "uuid" => Guid.Empty.ToString(),
        "date-time" => "2026-01-01T00:00:00Z",
        _ => string.Empty
    };
}
