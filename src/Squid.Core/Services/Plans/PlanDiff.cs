using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Idempotency;
using Squid.Message.Attributes;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans;

/// <summary>
/// Compares what an operation asks for with the resource as its canonical read answers it now. Only fields both sides have are compared (the
/// route ids and the space are skipped: they say which resource, not what changes); objects are compared field by field and arrays whole. A
/// <see cref="SecretFieldAttribute"/> field is never shown: a value sent for it is listed as set, with neither value, and inside an array it reads
/// as null. The current side is read with every secret left out. A delete lists every current field as going away.
/// </summary>
public static class PlanDiff
{
    private static readonly JsonSerializerOptions RequestOptions = new(JsonSerializerDefaults.Web);

    private static readonly string[] AlwaysSkipped = ["spaceId"];

    public static PlanDiffDto Unavailable(string reason) => new() { Available = false, UnavailableReason = reason };

    public static PlanDiffDto Compute(object current, object message, IReadOnlyCollection<string> routeProperties, bool deletes)
    {
        var requested = JsonSerializer.SerializeToNode(message, message.GetType(), RequestOptions) as JsonObject ?? new JsonObject();
        var currentNode = BestMatch(JsonSerializer.SerializeToNode(current, current.GetType(), IdempotencyJson.ResponseOptions) as JsonObject, requested);
        var changes = new List<PlanFieldChangeDto>();

        if (deletes) Removed(currentNode, changes);
        else Compare(currentNode, requested, message.GetType(), string.Empty, Skipped(routeProperties), changes);

        return new PlanDiffDto { Available = true, Changes = changes };
    }

    // A read often wraps the resource ({ environment: {...} }): compare with whichever object, the data or one of its object fields, shares most fields with the request.
    private static JsonObject BestMatch(JsonObject data, JsonObject requested)
    {
        if (data == null) return new JsonObject();

        var candidates = data.Select(p => p.Value).OfType<JsonObject>().Prepend(data);

        return candidates.OrderByDescending(c => requested.Count(p => c.ContainsKey(p.Key))).First();
    }

    private static HashSet<string> Skipped(IReadOnlyCollection<string> routeProperties) => new(routeProperties.Concat(AlwaysSkipped), StringComparer.OrdinalIgnoreCase);

    private static void Removed(JsonObject current, List<PlanFieldChangeDto> changes)
    {
        foreach (var (name, value) in current) changes.Add(new PlanFieldChangeDto { Path = $"/{name}", Current = ToElement(value) });
    }

    private static void Compare(JsonObject current, JsonObject requested, Type type, string pointer, HashSet<string> skipped, List<PlanFieldChangeDto> changes)
    {
        foreach (var (name, value) in requested)
        {
            if (pointer.Length == 0 && skipped.Contains(name)) continue;

            CompareField(current, name, value, PropertyOf(type, name), $"{pointer}/{name}", skipped, changes);
        }
    }

    private static void CompareField(JsonObject current, string name, JsonNode value, PropertyInfo property, string path, HashSet<string> skipped, List<PlanFieldChangeDto> changes)
    {
        if (IsSecret(property))
        {
            if (IsSet(value)) changes.Add(new PlanFieldChangeDto { Path = path, IsSecret = true });
            return;
        }

        if (!current.TryGetPropertyValue(name, out var existing)) return;

        if (existing is JsonObject existingObject && value is JsonObject requestedObject)
        {
            Compare(existingObject, requestedObject, property?.PropertyType, path, skipped, changes);
            return;
        }

        var masked = Masked(value, property?.PropertyType);

        if (!JsonNode.DeepEquals(existing, masked)) changes.Add(new PlanFieldChangeDto { Path = path, Current = ToElement(existing), Requested = ToElement(masked) });
    }

    /// <summary>A copy of <paramref name="node"/> with the value of every secret field (as declared on <paramref name="type"/>) replaced by null.</summary>
    public static JsonNode Masked(JsonNode node, Type type) => node switch
    {
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, IsSecret(PropertyOf(type, p.Key)) ? null : Masked(p.Value, PropertyOf(type, p.Key)?.PropertyType)))),
        JsonArray array => new JsonArray(array.Select(item => Masked(item, type == null ? null : MessageScopeDeclarations.ElementTypeOf(type))).ToArray()),
        _ => node?.DeepClone()
    };

    private static PropertyInfo PropertyOf(Type type, string jsonName) => type == null ? null : MessageScopeDeclarations.ScannableProperties(type).FirstOrDefault(p => string.Equals(p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? p.Name, jsonName, StringComparison.OrdinalIgnoreCase));

    private static bool IsSecret(PropertyInfo property) => property?.IsDefined(typeof(SecretFieldAttribute), true) == true;

    private static bool IsSet(JsonNode value) => value switch
    {
        null => false,
        JsonValue text when text.TryGetValue<string>(out var s) => !string.IsNullOrEmpty(s),
        _ => true
    };

    private static JsonElement? ToElement(JsonNode node) => node == null ? null : JsonSerializer.SerializeToElement(node);
}
