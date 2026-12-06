using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans;

/// <summary>
/// References between the operations of a plan: <c>{ "$ref": "&lt;ref&gt;", "path": "&lt;JSON pointer&gt;" }</c> in place of any route value or
/// body value, pointing into the result of an EARLIER operation. At plan time the result does not exist yet, so a reference is bound to a
/// placeholder of the target field's type (0 for a number, "" for a string, false for a flag, null otherwise): an id of 0 counts as "not
/// supplied", so the checks that need it wait for the apply, and the field is reported as deferred.
/// </summary>
public static class PlanReferences
{
    public const string RefProperty = "$ref";

    public const string PathProperty = "path";

    public static bool IsReference(JsonNode node) => node is JsonObject obj && obj.ContainsKey(RefProperty);

    /// <summary>Every reference in the operation, by its JSON pointer in the operation (<c>/routeValues/id</c>, <c>/body/variables/0/value</c>).</summary>
    public static IReadOnlyList<PlanReferenceSite> Find(PlanOperationDto operation)
    {
        var sites = new List<PlanReferenceSite>();

        foreach (var (name, value) in operation.RouteValues ?? []) Collect(JsonSerializer.SerializeToNode(value), $"/routeValues/{Escape(name)}", sites);

        if (operation.Body is { } body) Collect(JsonNode.Parse(body.GetRawText()), "/body", sites);

        return sites;
    }

    /// <summary>The problems with the operation's references: a malformed one, or one that does not point to an earlier operation.</summary>
    public static IReadOnlyList<PlanIssueDto> Validate(PlanOperationDto operation, IReadOnlyCollection<string> earlierRefs)
    {
        return Find(operation).Where(site => !IsValid(site, earlierRefs)).Select(site => new PlanIssueDto { Code = PlanIssueCodes.InvalidReference, Field = site.Field, Message = $"{site.Field} refers to '{site.Ref}', which is not an earlier operation of this plan (or has no JSON pointer path)" }).ToList();
    }

    /// <summary>A copy of <paramref name="node"/>, read as <paramref name="type"/>, with every reference replaced by a placeholder; each one is added to <paramref name="sites"/> under its JSON pointer in the message.</summary>
    public static JsonNode WithPlaceholders(JsonNode node, Type type, string pointer, List<PlanReferenceSite> sites)
    {
        if (TryReference(node, out var reference, out var path))
        {
            sites.Add(new PlanReferenceSite(pointer, reference, path));
            return Placeholder(type);
        }

        return node switch
        {
            JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, WithPlaceholders(p.Value, PropertyType(type, p.Key), $"{pointer}/{Escape(p.Key)}", sites)))),
            JsonArray array => new JsonArray(array.Select((item, i) => WithPlaceholders(item, ElementType(type), $"{pointer}/{i}", sites)).ToArray()),
            _ => node?.DeepClone()
        };
    }

    /// <summary>
    /// A copy of <paramref name="operation"/> (whose body binds as <paramref name="messageType"/>) with every reference replaced by the value its
    /// JSON pointer finds in the result of the earlier operation it names (<paramref name="results"/>, by ref). A value bound into a text field is
    /// taken as its literal text (an id 42 becomes "42"), as a route value always is. Refuses a reference whose result or path is not there.
    /// </summary>
    public static PlanOperationDto Resolve(PlanOperationDto operation, Type messageType, IReadOnlyDictionary<string, JsonNode> results)
    {
        var routeValues = operation.RouteValues?.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(Resolved(JsonSerializer.SerializeToNode(p.Value), null, results)));
        var body = operation.Body is { ValueKind: JsonValueKind.Object } given ? JsonSerializer.SerializeToElement(Resolved(JsonNode.Parse(given.GetRawText()), messageType, results)) : operation.Body;

        return new PlanOperationDto { Ref = operation.Ref, OperationId = operation.OperationId, RouteValues = routeValues, Body = body };
    }

    /// <summary>What the RFC 6901 JSON <paramref name="pointer"/> finds in <paramref name="node"/>; false when nothing is there.</summary>
    public static bool TryFind(JsonNode node, string pointer, out JsonNode found)
    {
        found = node;

        foreach (var segment in pointer.Split('/').Skip(1).Select(Unescape))
        {
            found = found switch
            {
                JsonObject obj when obj.TryGetPropertyValue(segment, out var child) => child,
                JsonArray array when int.TryParse(segment, out var index) && index >= 0 && index < array.Count => array[index],
                _ => null
            };

            if (found == null) return false;
        }

        return found != null;
    }

    private static JsonNode Resolved(JsonNode node, Type type, IReadOnlyDictionary<string, JsonNode> results)
    {
        if (TryReference(node, out var reference, out var path)) return AsFieldValue(Lookup(reference, path, results), type);

        return node switch
        {
            JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, Resolved(p.Value, PropertyType(type, p.Key), results)))),
            JsonArray array => new JsonArray(array.Select(item => Resolved(item, ElementType(type), results)).ToArray()),
            _ => node?.DeepClone()
        };
    }

    private static JsonNode Lookup(string reference, string path, IReadOnlyDictionary<string, JsonNode> results)
    {
        if (reference != null && path != null && results.TryGetValue(reference, out var result) && TryFind(result, path, out var found)) return found.DeepClone();

        throw new Exceptions.PlanOperationRejectedException(PlanIssueCodes.InvalidReference, $"The reference to '{reference}' at '{path}' finds nothing in that operation's result");
    }

    private static JsonNode AsFieldValue(JsonNode value, Type type) => IsText(type) && value is JsonValue { } scalar && scalar.GetValueKind() != JsonValueKind.String ? JsonValue.Create(scalar.ToJsonString()) : value;

    private static bool IsText(Type type) => type != null && (Nullable.GetUnderlyingType(type) ?? type) == typeof(string);

    private static string Unescape(string segment) => segment.Replace("~1", "/").Replace("~0", "~");

    /// <summary>The text a route value that is a reference binds as, for a property of <paramref name="type"/>.</summary>
    public static string RoutePlaceholder(Type type) => Placeholder(type)?.ToJsonString().Trim('"') ?? string.Empty;

    /// <summary>True when the validation failure on <paramref name="propertyName"/> (<c>Variables[0].Scopes[0].ScopeValue</c>) is about a referenced field or a field inside one.</summary>
    public static bool IsAbout(IEnumerable<PlanReferenceSite> sites, string propertyName)
    {
        var failed = Normalize(propertyName.Replace('[', '.').Replace("]", string.Empty));

        return sites.Any(site => Normalize(site.Field.Replace('/', '.')) is var field && (failed == field || failed.StartsWith(field + ".", StringComparison.Ordinal)));
    }

    public static bool TryReference(JsonNode node, out string reference, out string path)
    {
        reference = path = null;

        if (!IsReference(node)) return false;

        reference = ReadString(node[RefProperty]);
        path = ReadString(node[PathProperty]);

        return true;
    }

    private static void Collect(JsonNode node, string pointer, List<PlanReferenceSite> sites)
    {
        if (TryReference(node, out var reference, out var path))
        {
            sites.Add(new PlanReferenceSite(pointer, reference, path));
            return;
        }

        if (node is JsonObject obj) foreach (var (name, value) in obj) Collect(value, $"{pointer}/{Escape(name)}", sites);

        if (node is JsonArray array) for (var i = 0; i < array.Count; i++) Collect(array[i], $"{pointer}/{i}", sites);
    }

    private static bool IsValid(PlanReferenceSite site, IReadOnlyCollection<string> earlierRefs) => !string.IsNullOrEmpty(site.Ref) && earlierRefs.Contains(site.Ref) && site.Path != null && (site.Path.Length == 0 || site.Path.StartsWith('/'));

    private static string ReadString(JsonNode node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static JsonNode Placeholder(Type type)
    {
        var target = Nullable.GetUnderlyingType(type ?? typeof(object)) ?? type ?? typeof(object);

        if (target == typeof(string)) return JsonValue.Create(string.Empty);
        if (target == typeof(bool)) return JsonValue.Create(false);

        return IsNumber(target) ? JsonValue.Create(0) : null;
    }

    private static bool IsNumber(Type type) => type.IsPrimitive && type != typeof(char) && type != typeof(bool) && type != typeof(IntPtr) && type != typeof(UIntPtr) || type == typeof(decimal);

    private static Type PropertyType(Type type, string jsonName) => type == null ? null : MessageScopeDeclarations.ScannableProperties(type).FirstOrDefault(p => string.Equals(JsonName(p), jsonName, StringComparison.OrdinalIgnoreCase))?.PropertyType;

    private static string JsonName(PropertyInfo property) => property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? property.Name;

    private static Type ElementType(Type type) => type == null ? null : MessageScopeDeclarations.ElementTypeOf(type);

    private static string Escape(string segment) => segment.Replace("~", "~0").Replace("/", "~1");

    private static string Normalize(string path) => path.Trim('.').ToLowerInvariant();
}
