using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using Squid.Api.Plans;
using Squid.Core.Settings.Mcp;
using Squid.Message.Models.Plans;

namespace Squid.Api.Mcp;

/// <summary>
/// A tool call's arguments as the canonical operation they send, the space the call names (null: the X-Space-Id header's) and, for the apply of a
/// plan or a direct change, the idempotency key it names (null: none).
/// </summary>
public sealed record McpBoundArguments(PlanOperationDto Operation, int? SpaceId, string IdempotencyKey = null);

/// <summary>
/// Turns a tool call's arguments into the canonical operation it sends, in the shape a plan operation takes (route values + body), so the
/// operation binder binds it with the one rule of canonical routes. A tool that sends one message takes flat arguments: its route parameters
/// by name, <c>spaceId</c>, and the rest as the message's input, with the tool's defaults for what the call leaves out. A tool that previews one
/// command as a plan takes that command's arguments the same way and sends them as the one operation of a plan preview. The apply tool and a
/// tool that sends a direct change also take <c>idempotencyKey</c>. A tool that names its
/// operation takes <c>operationId</c>, <c>routeValues</c>, <c>query</c> and <c>spaceId</c>. Enum values may be names or numbers. Arguments of the
/// wrong shape are a protocol error (invalid params), never sent.
/// </summary>
public static class McpArguments
{
    /// <summary>The ref of the one operation a curated plan tool previews (a plan's every operation has one).</summary>
    public const string PlannedOperationRef = "op";

    private const string PlanOperationsProperty = "operations";

    private static readonly JsonSerializerOptions RestOptions = new(JsonSerializerDefaults.Web);

    private static readonly JsonSerializerOptions PlanOperationOptions = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public static McpBoundArguments Bind(McpTool tool, IDictionary<string, JsonElement> arguments, McpSetting setting, Func<string, Type> messageTypeOf)
    {
        var given = ToObject(arguments);
        var spaceId = TakeSpaceId(given);
        var idempotencyKey = tool.Definition.TakesIdempotencyKey ? TakeIdempotencyKey(given) : null;

        if (tool.Definition.NamesOperation) return new McpBoundArguments(NamedOperation(given, messageTypeOf), spaceId);

        var operation = FixedOperation(tool.Planned ?? tool.Operation, tool.Definition, given, setting);

        return new McpBoundArguments(tool.Planned == null ? operation : AsPlan(tool, operation), spaceId, idempotencyKey);
    }

    private static PlanOperationDto FixedOperation(CanonicalOperation target, McpToolDefinition definition, JsonObject given, McpSetting setting)
    {
        AddDefaults(given, definition.Defaults?.Invoke(setting));

        var routeValues = target.RouteParameters.Where(p => Find(given, p) != null).ToDictionary(p => p, p => ToElement(Take(given, p)), StringComparer.OrdinalIgnoreCase);

        return new PlanOperationDto { OperationId = target.OperationId, RouteValues = routeValues, Body = ToElement(WithEnumsAsNumbers(given, target.MessageType)) };
    }

    // The plan preview (the tool's own operation) whose one operation is the command the arguments describe, under ref PlannedOperationRef.
    private static PlanOperationDto AsPlan(McpTool tool, PlanOperationDto operation)
    {
        operation.Ref = PlannedOperationRef;

        return new PlanOperationDto
        {
            OperationId = tool.Operation.OperationId,
            RouteValues = [],
            Body = ToElement(new JsonObject { [PlanOperationsProperty] = new JsonArray(JsonSerializer.SerializeToNode(operation, PlanOperationOptions)) })
        };
    }

    private static PlanOperationDto NamedOperation(JsonObject given, Func<string, Type> messageTypeOf)
    {
        var operationId = OperationIdOf(given);
        var routeValues = ObjectArgument(given, McpToolCatalog.RouteValuesArgument);
        var query = ObjectArgument(given, McpToolCatalog.QueryArgument);

        return new PlanOperationDto { OperationId = operationId, RouteValues = routeValues.ToDictionary(p => p.Key, p => ToElement(p.Value), StringComparer.OrdinalIgnoreCase), Body = ToElement(WithEnumsAsNumbers(query, messageTypeOf(operationId))) };
    }

    // ── Arguments ───────────────────────────────────────────────────────────

    private static string OperationIdOf(JsonObject given)
    {
        if (Take(given, McpToolCatalog.OperationIdArgument) is JsonValue value && value.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id)) return id;

        throw InvalidParams($"{McpToolCatalog.OperationIdArgument} is required: an operation id from squid_search_operations");
    }

    private static JsonObject ToObject(IDictionary<string, JsonElement> arguments) => (JsonObject)JsonSerializer.SerializeToNode(arguments ?? new Dictionary<string, JsonElement>()) ?? new JsonObject();

    private static int? TakeSpaceId(JsonObject given)
    {
        var node = Take(given, McpToolCatalog.SpaceIdArgument);

        if (node == null) return null;

        if (node is JsonValue value && (value.TryGetValue<int>(out var id) || (value.TryGetValue<string>(out var text) && int.TryParse(text, out id)))) return id;

        throw InvalidParams($"{McpToolCatalog.SpaceIdArgument} is a space id (an integer, see squid_get_context)");
    }

    private static string TakeIdempotencyKey(JsonObject given)
    {
        var node = Take(given, McpToolCatalog.IdempotencyKeyArgument);

        if (node == null) return null;

        if (node is JsonValue value && value.TryGetValue<string>(out var key)) return key;

        throw InvalidParams($"{McpToolCatalog.IdempotencyKeyArgument} is a string");
    }

    private static JsonObject ObjectArgument(JsonObject given, string name) => Take(given, name) switch
    {
        null => new JsonObject(),
        JsonObject value => value,
        _ => throw InvalidParams($"{name} is a JSON object")
    };

    private static void AddDefaults(JsonObject given, JsonObject defaults)
    {
        foreach (var (name, value) in defaults ?? [])
        {
            if (Find(given, name) == null) given[name] = value?.DeepClone();
        }
    }

    // The argument named (in any case), removed from the arguments; null when absent or JSON null.
    private static JsonNode Take(JsonObject given, string name)
    {
        var key = given.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Key;

        if (key == null) return null;

        var node = given[key];
        given.Remove(key);

        return node;
    }

    private static JsonNode Find(JsonObject given, string name) => given.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    // The binder reads a body the way REST does (enums as numbers): an input that reads as the message with enum names is written back that way.
    private static JsonNode WithEnumsAsNumbers(JsonObject input, Type messageType)
    {
        if (messageType == null || input.Count == 0) return input;

        try
        {
            return JsonSerializer.SerializeToNode(input.Deserialize(messageType, McpJson.Options), messageType, RestOptions);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return input;
        }
    }

    private static JsonElement ToElement(JsonNode node) => node == null ? JsonSerializer.SerializeToElement<object>(null) : JsonSerializer.SerializeToElement(node);

    private static McpProtocolException InvalidParams(string message) => new(message, McpErrorCode.InvalidParams);
}
