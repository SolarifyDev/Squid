using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Squid.Message.Models.Deployments.ActionTypes;

/// <summary>
/// Writes a <see cref="PropertySchema"/> as JSON Schema: a shape with a <see cref="PropertySchema.Definition"/> is written once under the root's
/// <c>$defs</c> and as <c>{"$ref": "#/$defs/Name"}</c> wherever it is used, so a shape repeated in a schema (a probe, a lifecycle hook) is
/// answered once. Reading resolves the references back into the tree.
/// </summary>
public sealed class PropertySchemaJsonConverter : JsonConverter<PropertySchema>
{
    private const string DefsPrefix = "#/$defs/";

    public override void Write(Utf8JsonWriter writer, PropertySchema value, JsonSerializerOptions options) => WriteRoot(value).WriteTo(writer);

    public override PropertySchema Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var root = JsonNode.Parse(ref reader)?.AsObject();

        return root == null ? null : FromNode(root, root["$defs"]?.AsObject());
    }

    // ── Write ───────────────────────────────────────────────────────────────

    /// <summary>The schema as a JSON node, its named shapes under <c>$defs</c>.</summary>
    public static JsonObject WriteRoot(PropertySchema schema)
    {
        var defs = new Dictionary<string, PropertySchema>();
        var root = Body(schema, defs);
        var written = new JsonObject();

        for (var i = 0; i < defs.Count; i++)
        {
            var (name, shape) = defs.ElementAt(i);

            written[name] = Body(shape, defs);
        }

        if (written.Count > 0) root["$defs"] = written;

        return root;
    }

    private static JsonNode Node(PropertySchema schema, Dictionary<string, PropertySchema> defs)
    {
        if (schema.Definition == null) return Body(schema, defs);

        defs.TryAdd(schema.Definition, schema);

        return new JsonObject { ["$ref"] = DefsPrefix + schema.Definition };
    }

    private static JsonObject Body(PropertySchema schema, Dictionary<string, PropertySchema> defs)
    {
        var node = new JsonObject();

        if (schema.Type != null) node["type"] = schema.Type;
        if (schema.Description != null) node["description"] = schema.Description;
        if (schema.Enum != null) node["enum"] = new JsonArray(schema.Enum.Select(v => JsonValue.Create(v)).ToArray<JsonNode>());
        if (schema.MinLength != null) node["minLength"] = schema.MinLength;
        if (schema.Properties != null) node["properties"] = new JsonObject(schema.Properties.Select(p => KeyValuePair.Create(p.Key, Node(p.Value, defs))));
        if (schema.Required != null) node["required"] = new JsonArray(schema.Required.Select(r => (JsonNode)r).ToArray());
        if (schema.Values != null) node["additionalProperties"] = Node(schema.Values, defs);
        else if (schema.Properties != null && !schema.Open) node["additionalProperties"] = false;
        if (schema.Items != null) node["items"] = Node(schema.Items, defs);
        if (schema.AnyOf != null) node["anyOf"] = new JsonArray(schema.AnyOf.Select(a => Node(a, defs)).ToArray());
        if (schema.CaseInsensitive) node["caseInsensitive"] = true;

        return node;
    }

    // ── Read ────────────────────────────────────────────────────────────────

    private static PropertySchema FromNode(JsonObject node, JsonObject defs)
    {
        if (node["$ref"]?.GetValue<string>() is { } reference)
            return FromNode(defs![reference[DefsPrefix.Length..]]!.AsObject(), defs) with { Definition = reference[DefsPrefix.Length..] };

        var additional = node["additionalProperties"];

        return new PropertySchema
        {
            Type = node["type"]?.GetValue<string>(),
            Description = node["description"]?.GetValue<string>(),
            Enum = node["enum"]?.AsArray().Select(EnumValue).ToList(),
            MinLength = node["minLength"]?.GetValue<int>(),
            Properties = node["properties"]?.AsObject().ToDictionary(p => p.Key, p => FromNode(p.Value!.AsObject(), defs)),
            Required = node["required"]?.AsArray().Select(r => r!.GetValue<string>()).ToList(),
            Values = additional is JsonObject values ? FromNode(values, defs) : null,
            Open = node["properties"] != null && additional is not JsonValue,
            Items = node["items"] is JsonObject items ? FromNode(items, defs) : null,
            AnyOf = node["anyOf"]?.AsArray().Select(a => FromNode(a!.AsObject(), defs)).ToList(),
            CaseInsensitive = node["caseInsensitive"]?.GetValue<bool>() ?? false
        };
    }

    private static object EnumValue(JsonNode value) => value!.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? value.GetValue<bool>() : value.GetValue<string>();
}
