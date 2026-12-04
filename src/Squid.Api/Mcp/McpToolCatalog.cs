using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using Squid.Api.Plans;
using Squid.Core.Services.AiAgents.Contract;
using Squid.Core.Services.Messaging;
using Squid.Core.Settings.Mcp;
using Squid.Message.Models.AiAgents;

namespace Squid.Api.Mcp;

/// <summary>
/// The tools of the tool table (<see cref="McpTools.All"/> in the host) resolved once against the canonical route table. A tool that sends one message takes the arguments of the
/// operation that binds it (<see cref="CanonicalOperations.BindableFrom"/>): its route parameters, its input as the agent catalog describes it
/// (flattened: no <c>$ref</c>, no root <c>anyOf</c>) and, when the message works in a space, <c>spaceId</c>. No schema is written by hand
/// except the fixed shape of a tool that names its operation. The tools are resolved when <see cref="McpEndpoint.MapSquidMcp"/> maps the
/// endpoint, so a row whose message no canonical operation binds stops the host from starting instead of failing every MCP call.
/// </summary>
public sealed class McpToolCatalog(CanonicalOperations operations, IOperationCatalog catalog, McpSetting setting, IReadOnlyList<McpToolDefinition> definitions)
{
    public const string SpaceIdArgument = "spaceId";

    public const string OperationIdArgument = "operationId";

    public const string RouteValuesArgument = "routeValues";

    public const string QueryArgument = "query";

    private readonly Lazy<IReadOnlyList<McpTool>> _tools = new(() => definitions.Select(d => Resolve(d, operations, catalog, setting)).ToList());

    public IReadOnlyList<McpTool> Tools => _tools.Value;

    public McpTool Find(string name) => Tools.FirstOrDefault(t => string.Equals(t.Definition.Name, name, StringComparison.Ordinal));

    /// <summary>The message the canonical operation <paramref name="operationId"/> sends; null when no operation has the id.</summary>
    public Type MessageTypeOf(string operationId) => operations.Find(operationId)?.MessageType;

    private static McpTool Resolve(McpToolDefinition definition, CanonicalOperations operations, IOperationCatalog catalog, McpSetting setting)
    {
        if (definition.NamesOperation) return new McpTool(definition, null, ProtocolToolOf(definition, NamedOperationSchema(), definition.Usage));

        var operation = operations.BindableFrom(definition.MessageType) ?? throw new InvalidOperationException($"MCP tool {definition.Name}: no canonical operation binds {definition.MessageType.Name} from a request");
        var description = catalog.Describe(operation.OperationId) ?? throw new InvalidOperationException($"MCP tool {definition.Name}: the agent catalog does not describe {operation.OperationId}");
        var schema = OperationSchema(description, definition.Defaults?.Invoke(setting));

        return new McpTool(definition, operation, ProtocolToolOf(definition, schema, $"{MessageMetadata.SummaryOf(definition.MessageType)} {definition.Usage}"));
    }

    private static Tool ProtocolToolOf(McpToolDefinition definition, JsonObject schema, string description) => new()
    {
        Name = definition.Name,
        Title = definition.Title,
        Description = description,
        InputSchema = JsonSerializer.SerializeToElement(schema),
        Annotations = McpToolAnnotations.Of(definition)
    };

    // ── Schemas ─────────────────────────────────────────────────────────────

    private static JsonObject OperationSchema(AgentOperationDescriptionDto description, JsonObject defaults)
    {
        var schema = description.InputSchema is { ValueKind: JsonValueKind.Object } input ? JsonNode.Parse(input.GetRawText())!.AsObject() : new JsonObject();
        var properties = PropertiesOf(schema);

        schema["type"] = "object";

        foreach (var parameter in description.RouteParameters) AddRequired(schema, properties, parameter.Name, JsonNode.Parse(parameter.Schema.GetRawText()));

        if (description.Space.Scoped && !HasProperty(properties, SpaceIdArgument)) properties[SpaceIdArgument] = SpaceIdSchema();

        ApplyDefaults(properties, defaults);

        return schema;
    }

    private static JsonObject NamedOperationSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            [OperationIdArgument] = new JsonObject { ["type"] = "string", ["description"] = "The operation's id, as squid_search_operations returns it." },
            [RouteValuesArgument] = new JsonObject { ["type"] = "object", ["description"] = "A value for each route parameter of the operation (see squid_describe_operation).", ["additionalProperties"] = true },
            [QueryArgument] = new JsonObject { ["type"] = "object", ["description"] = "The operation's input (its query parameters), as squid_describe_operation describes it.", ["additionalProperties"] = true },
            [SpaceIdArgument] = SpaceIdSchema()
        },
        ["required"] = new JsonArray(OperationIdArgument)
    };

    private static JsonObject SpaceIdSchema() => new() { ["type"] = "integer", ["description"] = "The space to work in (see squid_get_context); without it, the space of the X-Space-Id header." };

    private static JsonObject PropertiesOf(JsonObject schema)
    {
        if (schema["properties"] is JsonObject properties) return properties;

        properties = new JsonObject();
        schema["properties"] = properties;

        return properties;
    }

    private static void AddRequired(JsonObject schema, JsonObject properties, string name, JsonNode propertySchema)
    {
        properties[name] = propertySchema;

        var required = schema["required"] as JsonArray ?? new JsonArray();

        if (!required.Any(r => string.Equals(r?.GetValue<string>(), name, StringComparison.Ordinal))) required.Add(name);

        schema["required"] = required;
    }

    private static void ApplyDefaults(JsonObject properties, JsonObject defaults)
    {
        foreach (var (name, value) in defaults ?? [])
        {
            if (properties.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value is JsonObject property) property["default"] = value?.DeepClone();
        }
    }

    private static bool HasProperty(JsonObject properties, string name) => properties.Any(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase));
}
