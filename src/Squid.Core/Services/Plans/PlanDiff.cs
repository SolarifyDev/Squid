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
/// as null. A <see cref="SecretWhenAttribute"/> field (a sensitive variable's value) is hidden the same way on every object whose flag is set, on
/// both sides; a request that sets a hidden value is listed as set, never compared with the stored one. The current side is read with every
/// secret left out and masked by its own type. A delete lists every current field, masked, as going away.
/// </summary>
public static class PlanDiff
{
    private static readonly JsonSerializerOptions RequestOptions = new(JsonSerializerDefaults.Web);

    private static readonly string[] AlwaysSkipped = ["spaceId"];

    public static PlanDiffDto Unavailable(string reason) => new() { Available = false, UnavailableReason = reason };

    public static PlanDiffDto Compute(object current, object message, IReadOnlyCollection<string> routeProperties, bool deletes)
    {
        var requested = JsonSerializer.SerializeToNode(message, message.GetType(), RequestOptions) as JsonObject ?? new JsonObject();
        var currentNode = BestMatch(Masked(JsonSerializer.SerializeToNode(current, current.GetType(), IdempotencyJson.ResponseOptions), current.GetType()) as JsonObject, requested);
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
        if (IsHidden(property, value?.Parent as JsonObject) || IsHidden(property, current))
        {
            if (IsSet(value)) changes.Add(SecretChange(path));
            return;
        }

        if (!current.TryGetPropertyValue(name, out var existing)) return;

        if (existing is JsonObject existingObject && value is JsonObject requestedObject)
        {
            Compare(existingObject, requestedObject, property?.PropertyType, path, skipped, changes);
            return;
        }

        CompareValue(existing, value, property?.PropertyType, path, changes);
    }

    // Both sides are masked with the request's type too (a read answers the same shape) and only masked values are ever compared. When they are
    // equal but the request sets a hidden value, the field is listed as set: whether that value equals the stored one is never told.
    private static void CompareValue(JsonNode existing, JsonNode value, Type type, string path, List<PlanFieldChangeDto> changes)
    {
        var (current, masked) = (Masked(existing, type), Masked(value, type));

        if (!JsonNode.DeepEquals(current, masked)) changes.Add(new PlanFieldChangeDto { Path = path, Current = ToElement(current), Requested = ToElement(masked) });
        else if (SetsAHiddenValue(value, type)) changes.Add(SecretChange(path));
    }

    private static bool SetsAHiddenValue(JsonNode node, Type type) => node switch
    {
        JsonObject obj => obj.Any(p => IsHidden(PropertyOf(type, p.Key), obj) ? IsSet(p.Value) : SetsAHiddenValue(p.Value, PropertyOf(type, p.Key)?.PropertyType)),
        JsonArray array => array.Any(item => SetsAHiddenValue(item, type == null ? null : MessageScopeDeclarations.ElementTypeOf(type))),
        _ => false
    };

    private static PlanFieldChangeDto SecretChange(string path) => new() { Path = path, IsSecret = true };

    /// <summary>
    /// A copy of <paramref name="node"/> with the value of every secret field (as declared on <paramref name="type"/>) replaced by null: a
    /// <see cref="SecretFieldAttribute"/> field always, a <see cref="SecretWhenAttribute"/> field on each object whose flag is true.
    /// </summary>
    public static JsonNode Masked(JsonNode node, Type type) => node switch
    {
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, IsHidden(PropertyOf(type, p.Key), obj) ? null : Masked(p.Value, PropertyOf(type, p.Key)?.PropertyType)))),
        JsonArray array => new JsonArray(array.Select(item => Masked(item, type == null ? null : MessageScopeDeclarations.ElementTypeOf(type))).ToArray()),
        _ => node?.DeepClone()
    };

    private static PropertyInfo PropertyOf(Type type, string jsonName) => type == null ? null : MessageScopeDeclarations.ScannableProperties(type).FirstOrDefault(p => string.Equals(p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? p.Name, jsonName, StringComparison.OrdinalIgnoreCase));

    private static bool IsHidden(PropertyInfo property, JsonObject owner) => IsSecret(property) || IsSecretOn(property, owner);

    private static bool IsSecret(PropertyInfo property) => property?.IsDefined(typeof(SecretFieldAttribute), true) == true;

    // A value that is a secret only where its object's flag is set (a sensitive variable's value). The flag is read under the owner's JSON name for it.
    private static bool IsSecretOn(PropertyInfo property, JsonObject owner)
    {
        if (owner == null || property?.GetCustomAttribute<SecretWhenAttribute>() is not { } when) return false;

        var flag = owner.FirstOrDefault(p => string.Equals(p.Key, when.FlagProperty, StringComparison.OrdinalIgnoreCase)).Value;

        return flag is JsonValue value && value.TryGetValue<bool>(out var set) && set;
    }

    private static bool IsSet(JsonNode value) => value switch
    {
        null => false,
        JsonValue text when text.TryGetValue<string>(out var s) => !string.IsNullOrEmpty(s),
        _ => true
    };

    private static JsonElement? ToElement(JsonNode node) => node == null ? null : JsonSerializer.SerializeToElement(node);
}
