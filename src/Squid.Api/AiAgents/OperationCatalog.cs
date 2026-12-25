using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Api.OpenApi;
using Squid.Api.Plans;
using Squid.Api.Routing;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.AiAgents.Contract;
using Squid.Core.Services.Messaging;
using Squid.Core.Services.Plans;
using Squid.Message.Enums;
using Squid.Message.Models.AiAgents;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.AiAgents;

/// <summary>
/// <see cref="IOperationCatalog"/> over the canonical route table the operation binder binds from: every canonical operation whose message it
/// binds from a request (one whose action builds the message itself, or whose message is unknown, cannot be named by an agent). Each fact is
/// read from the source the OpenAPI document is generated from — the message's summary, risk and see-also hint (<see cref="OperationMessage"/>), its agent
/// facts (<see cref="AgentOperationFacts"/>), its permissions and space behaviour, and its schemas from the document's own schema generator —
/// so the catalog and the document cannot disagree. Read once; a description is built on first request.
/// </summary>
public sealed class OperationCatalog(CanonicalOperations operations, MediatorMessageCatalog messages, IPlannableOperations plannable, ISchemaGenerator schemas) : IOperationCatalog
{
    private readonly Lazy<IReadOnlyList<CatalogedOperation>> _operations = new(() => operations.All.Where(IsNameable).Select(o => Catalog(o, plannable)).ToList());

    private readonly ConcurrentDictionary<string, AgentOperationDescriptionDto> _descriptions = new(StringComparer.Ordinal);

    public IReadOnlyList<CatalogedOperation> Operations => _operations.Value;

    public AgentOperationDescriptionDto Describe(string operationId)
    {
        if (string.IsNullOrWhiteSpace(operationId) || operations.Find(operationId) is not { } operation || !IsNameable(operation)) return null;

        return _descriptions.GetOrAdd(operation.OperationId, _ => BuildDescription(operation));
    }

    // An agent can name the operation when the binder binds its message from a request.
    private static bool IsNameable(CanonicalOperation operation) => operation.MessageType != null && !operation.Derived;

    private static CatalogedOperation Catalog(CanonicalOperation operation, IPlannableOperations plannable) => new(Summarize(operation, plannable), PermissionsOf(MessageOf(operation)), MessageMetadata.IsInteractiveSessionOnly(operation.MessageType));

    private static AgentOperationDto Summarize(CanonicalOperation operation, IPlannableOperations plannable)
    {
        var message = MessageOf(operation);
        var facts = AgentOperationFacts.Of(message.Type, plannable);

        return new AgentOperationDto { OperationId = operation.OperationId, Summary = message.Summary, HttpMethod = operation.HttpMethod, Path = "/" + operation.Template, Kind = AgentOperationFacts.KindOf(message.Type), Risk = message.Risk, Agent = facts, How = AgentOperationFacts.HowOf(message.Type, facts) };
    }

    // ── Description ──────────────────────────────────────────────────────────

    private AgentOperationDescriptionDto BuildDescription(CanonicalOperation operation)
    {
        var message = MessageOf(operation);
        var input = OpenApiSchemaFlattener.Generate(schemas, message.Type);
        var routeParameters = RouteParametersOf(operation, input);
        var body = WithoutRouteProperties(input, operation);
        var location = InputLocationOf(operation);

        return new AgentOperationDescriptionDto
        {
            Operation = Summarize(operation, plannable),
            RouteParameters = routeParameters,
            InputLocation = location,
            InputSchema = ToElement(body),
            DataSchema = DataSchemaOf(message.Type),
            Permissions = PermissionsOf(message),
            Space = SpaceOf(message),
            Example = ExampleOf(routeParameters, body, location),
            See = MessageMetadata.SeeAlsoOf(message.Type)
        };
    }

    // A route parameter is described by the schema of the message property it fills (an element of it when the property is a collection).
    private static List<AgentRouteParameterDto> RouteParametersOf(CanonicalOperation operation, JsonObject input) => operation.RouteParameters.Select(name => new AgentRouteParameterDto { Name = name, Schema = ToElement(RouteParameterSchema(operation, input, name)).Value }).ToList();

    private static JsonNode RouteParameterSchema(CanonicalOperation operation, JsonObject input, string name)
    {
        var property = PropertySchemaOf(input, operation, name);

        return property?["type"]?.GetValue<string>() == "array" ? property["items"] : property ?? new JsonObject { ["type"] = "string" };
    }

    private static JsonObject WithoutRouteProperties(JsonObject input, CanonicalOperation operation)
    {
        var body = (JsonObject)input.DeepClone();

        foreach (var name in operation.RouteParameters.Select(p => JsonNameOf(operation, p)).Where(n => n != null)) Remove(body, name);

        return body;
    }

    private static void Remove(JsonObject schema, string jsonName)
    {
        if (schema["properties"] is JsonObject properties && properties.FirstOrDefault(p => string.Equals(p.Key, jsonName, StringComparison.OrdinalIgnoreCase)).Key is { } key) properties.Remove(key);

        if (schema["required"] is JsonArray required && required.FirstOrDefault(r => string.Equals(r?.GetValue<string>(), jsonName, StringComparison.OrdinalIgnoreCase)) is { } listed) required.Remove(listed);
    }

    private static JsonNode PropertySchemaOf(JsonObject input, CanonicalOperation operation, string routeParameter) => JsonNameOf(operation, routeParameter) is { } name && input["properties"] is JsonObject properties ? properties.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value : null;

    private static string JsonNameOf(CanonicalOperation operation, string routeParameter) => RouteValueBinder.FindProperty(operation.MessageType, routeParameter) is { } property ? JsonNamingPolicy.CamelCase.ConvertName(property.Name) : null;

    private JsonElement? DataSchemaOf(Type messageType) => EnvelopeData.DataTypeOf(messages.ResponseOf(messageType)) is { } data ? ToElement(OpenApiSchemaFlattener.Generate(schemas, data)) : null;

    private static List<AgentPermissionDto> PermissionsOf(OperationMessage message) => message.RequiredPermissions.Select(p => new AgentPermissionDto
    {
        Name = p.ToString(),
        Scope = p.GetScope().ToString(),
        UnlessSelf = message.WaivedForSelf.Contains(p),
        UnlessNamed = message.UnlessNamed(p),
        InRunbookContext = message.RunbookContextPermissionFor(p)?.ToString()
    }).ToList();

    private static AgentSpaceScopeDto SpaceOf(OperationMessage message) => new() { Scoped = message.IsSpaceScoped, Header = message.IsSpaceScoped ? SpaceScopeFilter.HeaderName : null, Required = message.RequiresSpace };

    // The canonical route convention binds a GET or DELETE message from the query string, since those requests carry no body.
    private static string InputLocationOf(CanonicalOperation operation) => operation.HttpMethod is "GET" or "DELETE" ? AgentOperationDescriptionDto.QueryInput : AgentOperationDescriptionDto.BodyInput;

    private static AgentOperationExampleDto ExampleOf(List<AgentRouteParameterDto> routeParameters, JsonObject body, string location) => new()
    {
        RouteValues = routeParameters.ToDictionary(p => p.Name, p => ToElement(OpenApiSchemaExample.Of(JsonNode.Parse(p.Schema.GetRawText())) ?? string.Empty).Value),
        InputLocation = location,
        Input = ToElement(OpenApiSchemaExample.Of(body))
    };

    private static OperationMessage MessageOf(CanonicalOperation operation) => new(operation.MessageType, operation.Derived);

    private static JsonElement? ToElement(JsonNode node) => node == null ? null : JsonSerializer.SerializeToElement(node);
}
