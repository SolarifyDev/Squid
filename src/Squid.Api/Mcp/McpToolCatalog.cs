using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using Squid.Api.Plans;
using Squid.Core.Services.AiAgents.Contract;
using Squid.Core.Services.Idempotency;
using Squid.Core.Services.Messaging;
using Squid.Core.Settings.Mcp;
using Squid.Message.Models.AiAgents;

namespace Squid.Api.Mcp;

/// <summary>
/// The tools of the tool table (<see cref="McpTools.All"/> in the host) resolved once against the canonical route table. A tool that sends one message takes the arguments of the
/// operation that binds it (<see cref="CanonicalOperations.BindableFrom"/>): its route parameters, its input as the agent catalog describes it
/// (flattened: no <c>$ref</c>, no root <c>anyOf</c>) and, when the message works in a space, <c>spaceId</c>. No schema is written by hand
/// except the fixed shape of a tool that names its operation. A tool that previews one command as a plan takes that command's arguments; the
/// apply tool takes its message's arguments with an <c>idempotencyKey</c> and without <c>confirmationMethod</c>; a tool that sends a direct change takes
/// its message's arguments with an <c>idempotencyKey</c>. The tools are resolved when <see cref="McpEndpoint.MapSquidMcp"/> maps the
/// endpoint, so a row whose message no canonical operation binds stops the host from starting instead of failing every MCP call.
/// </summary>
public sealed class McpToolCatalog(CanonicalOperations operations, IOperationCatalog catalog, McpSetting setting, IReadOnlyList<McpToolDefinition> definitions)
{
    public const string SpaceIdArgument = "spaceId";

    public const string OperationIdArgument = "operationId";

    public const string RouteValuesArgument = "routeValues";

    public const string QueryArgument = "query";

    public const string IdempotencyKeyArgument = "idempotencyKey";

    /// <summary>How the plan was confirmed: never an argument of the apply tool, since only the server says it (resend or elicitation).</summary>
    public const string ConfirmationMethodProperty = "confirmationMethod";

    private readonly Lazy<IReadOnlyList<McpTool>> _tools = new(() => definitions.Select(d => Resolve(d, operations, catalog, setting)).ToList());

    public IReadOnlyList<McpTool> Tools => _tools.Value;

    public McpTool Find(string name) => Tools.FirstOrDefault(t => string.Equals(t.Definition.Name, name, StringComparison.Ordinal));

    /// <summary>The message the canonical operation <paramref name="operationId"/> sends; null when no operation has the id.</summary>
    public Type MessageTypeOf(string operationId) => operations.Find(operationId)?.MessageType;

    private static McpTool Resolve(McpToolDefinition definition, CanonicalOperations operations, IOperationCatalog catalog, McpSetting setting)
    {
        if (definition.NamesOperation) return new McpTool(definition, null, ProtocolToolOf(definition, NamedOperationSchema(), definition.Usage));

        var operation = BindableFrom(operations, definition, definition.MessageType);
        var planned = definition.PlannedType == null ? null : BindableFrom(operations, definition, definition.PlannedType);
        var description = catalog.Describe((planned ?? operation).OperationId) ?? throw new InvalidOperationException($"MCP tool {definition.Name}: the agent catalog does not describe {(planned ?? operation).OperationId}");
        var schema = OperationSchema(description, definition.Defaults?.Invoke(setting));

        if (definition.AppliesPlan) AdaptToApply(schema);

        if (definition.SendsChange) PropertiesOf(schema)[IdempotencyKeyArgument] = IdempotencyKeySchema("Optional. The same key and arguments answer the first result again; without it, a key derived from the arguments is used, so pass a new key to get a fresh answer for the same arguments.");

        return new McpTool(definition, operation, ProtocolToolOf(definition, schema, $"{MessageMetadata.SummaryOf(definition.PlannedType ?? definition.MessageType)} {definition.Usage}"), planned);
    }

    private static CanonicalOperation BindableFrom(CanonicalOperations operations, McpToolDefinition definition, Type messageType) => operations.BindableFrom(messageType) ?? throw new InvalidOperationException($"MCP tool {definition.Name}: no canonical operation binds {messageType.Name} from a request");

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

    // The apply tool takes an idempotency key (one derived from the token when the call names none) and never says itself how a plan was confirmed.
    private static void AdaptToApply(JsonObject schema)
    {
        var properties = PropertiesOf(schema);

        properties.Remove(ConfirmationMethodProperty);

        if (schema["required"] is JsonArray required) schema["required"] = new JsonArray(required.Where(r => r?.GetValue<string>() != ConfirmationMethodProperty).Select(r => r!.DeepClone()).ToArray());

        properties[IdempotencyKeyArgument] = IdempotencyKeySchema("Optional. Applying again with the same key and arguments answers the first result instead of running twice; without it, a key derived from the token is used.");
    }

    private static JsonObject IdempotencyKeySchema(string description) => new()
    {
        ["type"] = "string",
        ["maxLength"] = IdempotencyHeaders.MaxKeyLength,
        ["pattern"] = IdempotencyHeaders.KeyPattern,
        ["description"] = description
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
