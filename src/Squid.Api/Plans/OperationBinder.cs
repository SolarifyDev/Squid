using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Api.OpenApi;
using Squid.Api.Routing;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Message.Contracts;
using Squid.Message.Models.Plans;

namespace Squid.Api.Plans;

/// <summary>
/// <see cref="IOperationBinder"/> over the hosted canonical routes: finds the operation by its OpenAPI id, reads the body as the operation's
/// message (with the JSON options the API binds requests with), then merges the route values over it with <see cref="RouteValueBinder"/>, the
/// one binding rule of canonical routes. A reference to an earlier result binds to a placeholder. The canonical read on the same route is bound
/// with the same route values, for the diff of an update or delete.
/// </summary>
public sealed class OperationBinder(CanonicalOperations operations, MediatorMessageCatalog catalog) : IOperationBinder
{
    private static readonly JsonSerializerOptions BodyOptions = new(JsonSerializerDefaults.Web);

    public BoundOperation Bind(PlanOperationDto operation)
    {
        var target = Find(operation.OperationId);
        var references = new List<PlanReferenceSite>();
        var message = ReadBody(operation, target, references);
        var routeValues = RouteValues(operation, target);
        var routeProperties = MergeRouteValues(message, routeValues, references);

        return new BoundOperation(message, target.HttpMethod, catalog.ResponseOf(target.MessageType), routeProperties, references, BindRead(target, message, references, routeValues));
    }

    private CanonicalOperation Find(string operationId)
    {
        var target = operations.Find(operationId);

        if (target == null)
            throw new PlanOperationRejectedException(PlanIssueCodes.UnknownOperation, $"No canonical operation has the id '{operationId}'; take operation ids from the canonical OpenAPI document");

        if (target.MessageType == null || target.Derived)
            throw new PlanOperationRejectedException(PlanIssueCodes.OperationNotPlannable, $"{operationId} builds its message itself, so it cannot be bound from a plan");

        return target;
    }

    private static object ReadBody(PlanOperationDto operation, CanonicalOperation target, List<PlanReferenceSite> references)
    {
        if (operation.Body is not { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } body) return Activator.CreateInstance(target.MessageType);

        if (body.ValueKind != JsonValueKind.Object)
            throw new PlanOperationRejectedException(PlanIssueCodes.InvalidBody, $"The body of {target.OperationId} is a JSON object");

        var bound = PlanReferences.WithPlaceholders(JsonNode.Parse(body.GetRawText()), target.MessageType, string.Empty, references);

        try
        {
            return bound.Deserialize(target.MessageType, BodyOptions) ?? Activator.CreateInstance(target.MessageType);
        }
        catch (JsonException ex)
        {
            throw new PlanOperationRejectedException(PlanIssueCodes.InvalidBody, $"The body of {target.OperationId} does not match {target.MessageType.Name}: {ex.Message}");
        }
    }

    // Every route parameter is required, as it is in the URL; a value is taken as its literal text, and a reference as a reference.
    private static IReadOnlyDictionary<string, JsonElement> RouteValues(PlanOperationDto operation, CanonicalOperation target)
    {
        var given = new Dictionary<string, JsonElement>(operation.RouteValues ?? [], StringComparer.OrdinalIgnoreCase);
        var missing = target.RouteParameters.Where(p => !given.ContainsKey(p)).ToList();

        if (missing.Count > 0)
            throw new PlanOperationRejectedException(PlanIssueCodes.MissingRouteValue, $"{target.OperationId} ({target.HttpMethod} {target.Template}) needs the route value(s) {string.Join(", ", missing)}");

        return target.RouteParameters.ToDictionary(p => p, p => given[p], StringComparer.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> MergeRouteValues(object message, IReadOnlyDictionary<string, JsonElement> routeValues, List<PlanReferenceSite> references)
    {
        var texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var properties = new List<string>();

        foreach (var (name, value) in routeValues)
        {
            var property = RouteValueBinder.FindProperty(message.GetType(), name);

            if (property == null) continue;

            texts[name] = RouteText(value, property, references);
            properties.Add(property.Name);
        }

        MergeTexts(message, texts);

        return properties;
    }

    // A route value the property cannot hold (text for a number) fails the same way the URL would fail to bind it.
    private static void MergeTexts(object message, Dictionary<string, string> texts)
    {
        try
        {
            RouteValueBinder.Merge(message, texts);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new PlanOperationRejectedException(PlanIssueCodes.InvalidBody, $"A route value does not fit {message.GetType().Name}: {ex.Message}");
        }
    }

    private static string RouteText(JsonElement value, PropertyInfo property, List<PlanReferenceSite> references)
    {
        if (!PlanReferences.TryReference(JsonSerializer.SerializeToNode(value), out var reference, out var path)) return Literal(value);

        references.Add(new PlanReferenceSite("/" + JsonNamingPolicy.CamelCase.ConvertName(property.Name), reference, path));

        return PlanReferences.RoutePlaceholder(MessageScopeDeclarations.ElementTypeOf(property.PropertyType) ?? property.PropertyType);
    }

    private static string Literal(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => value.GetRawText()
    };

    private BoundOperation BindRead(CanonicalOperation target, object writeMessage, IReadOnlyList<PlanReferenceSite> writeReferences, IReadOnlyDictionary<string, JsonElement> routeValues)
    {
        if (target.HttpMethod == HttpMethods.Post || operations.ReadOf(target) is not { } read) return null;

        var message = Activator.CreateInstance(read.MessageType);
        var references = new List<PlanReferenceSite>();
        var routeProperties = MergeRouteValues(message, routeValues, references);

        CopyReadContext(writeMessage, writeReferences, message, references, routeProperties);

        return new BoundOperation(message, read.HttpMethod, catalog.ResponseOf(read.MessageType), routeProperties, references);
    }

    private static void CopyReadContext(object writeMessage, IReadOnlyList<PlanReferenceSite> writeReferences, object readMessage, List<PlanReferenceSite> readReferences, IReadOnlyList<string> readRouteProperties)
    {
        if (writeMessage is IRunbookProcessScoped && readMessage is IRunbookProcessScoped)
            CopyContextProperty(writeMessage, writeReferences, readMessage, readReferences, readRouteProperties, nameof(IRunbookProcessScoped.RunbookId));

        CopyContextProperty(writeMessage, writeReferences, readMessage, readReferences, readRouteProperties, "ProjectId");
    }

    private static void CopyContextProperty(object writeMessage, IReadOnlyList<PlanReferenceSite> writeReferences, object readMessage, List<PlanReferenceSite> readReferences, IReadOnlyList<string> readRouteProperties, string propertyName)
    {
        if (readRouteProperties.Contains(propertyName, StringComparer.OrdinalIgnoreCase)) return;

        var source = writeMessage.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
        var destination = readMessage.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);

        if (source == null || destination == null || !destination.CanWrite) return;

        var reference = writeReferences.FirstOrDefault(r => PlanReferences.IsAbout([r], propertyName));

        if (reference != null) readReferences.Add(reference);

        var value = source.GetValue(writeMessage);

        if (value == null) return;

        var targetType = Nullable.GetUnderlyingType(destination.PropertyType) ?? destination.PropertyType;

        if (value.GetType() != targetType) return;

        if (value is int id && id <= 0) return;

        destination.SetValue(readMessage, value);
    }
}
