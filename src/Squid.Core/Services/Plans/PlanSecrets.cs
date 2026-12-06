using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Services.ResourceTypes;
using Squid.Core.Services.Messaging;
using Squid.Core.Services.Security;
using Squid.Message.Attributes;
using Squid.Message.Models.Plans;
using Squid.Message.Models.Secrets;

namespace Squid.Core.Services.Plans;

/// <summary>
/// Secrets in a plan: <c>{"$secret": "new", "label": "…", "purpose": "…"}</c> where a secret value goes asks a person to enter it on Squid's own
/// page; <c>{"$secret": "&lt;slotId&gt;"}</c> uses the value they entered; <c>{"$secret": "generate"}</c> has the server make a strong one up.
/// Only a secret field takes one (a <c>[SecretField]</c> property, inside one, a <c>[SecretWhen]</c> property whose flag is set, or a
/// <c>[SecretWhenKey]</c> step property value whose key the action type catalog marks Secret), and never a route value. The request, and so the
/// token, the idempotency of the apply call, the events and the logs, only ever hold the marker: the value replaces it right before an operation
/// is bound for real, and a <see cref="Placeholder"/> replaces it whenever an operation is bound to be looked at.
/// </summary>
public static partial class PlanSecrets
{
    public const string SecretProperty = "$secret";

    public const string LabelProperty = "label";

    public const string PurposeProperty = "purpose";

    public const string New = "new";

    public const string Generate = "generate";

    /// <summary>What a secret field holds while an operation is only looked at (previewed, summarised): never the value.</summary>
    public const string Placeholder = "(secret)";

    private const string BodyPointer = "/body";

    public static bool IsSecret(JsonNode node) => node is JsonObject obj && obj.ContainsKey(SecretProperty);

    /// <summary>The marker that uses the value of slot <paramref name="slotId"/>.</summary>
    public static JsonObject SlotReference(string slotId) => new() { [SecretProperty] = slotId };

    /// <summary>
    /// Every secret marker in the operation, by its JSON pointer in the operation (<c>/routeValues/id</c>, <c>/body/variables/0/value</c>).
    /// </summary>
    public static IReadOnlyList<PlanSecretSite> Find(PlanOperationDto operation)
    {
        var sites = new List<PlanSecretSite>();

        foreach (var (name, value) in operation.RouteValues ?? []) Collect(JsonSerializer.SerializeToNode(value), $"/routeValues/{Escape(name)}", sites);

        if (BodyOf(operation) is { } body) Collect(body, BodyPointer, sites);

        return sites;
    }

    /// <summary>Whether the site is in the body (a route value never holds a secret).</summary>
    public static bool IsInBody(PlanSecretSite site) => site.Field.StartsWith(BodyPointer + "/", StringComparison.Ordinal);

    /// <summary>The site's pointer in the message the body binds as (<c>/body/password</c> → <c>/password</c>).</summary>
    public static string MessageField(PlanSecretSite site) => IsInBody(site) ? site.Field[BodyPointer.Length..] : site.Field;

    /// <summary>
    /// Whether the body site of <paramref name="operation"/> is a secret field of <paramref name="messageType"/>: the property it names, or one it
    /// is inside, is a <c>[SecretField]</c>, or a <c>[SecretWhen]</c> whose flag is set on its object. Inside a <c>[ShapedByResourceType]</c>
    /// object (an account's credentials) only a field the resource type catalog marks secret for the message's type is (<see cref="ResourceTypeSecrets"/>).
    /// </summary>
    public static bool IsSecretField(PlanOperationDto operation, PlanSecretSite site, Type messageType)
    {
        JsonNode node = BodyOf(operation);
        var type = messageType;
        var segments = MessageField(site).Split('/').Skip(1).Select(Unescape).ToList();

        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];

            if (node is JsonObject obj)
            {
                var property = SecretJson.PropertyOf(type, segment);

                if (ResourceTypeSubject.IsShaped(property) && i + 1 < segments.Count) return ResourceTypeSecrets.IsSecretMember(type, obj, property, segments[i + 1]);

                if (SecretJson.IsHidden(property, obj)) return true;

                (node, type) = (obj[segment], property?.PropertyType);
            }
            else if (node is JsonArray array && int.TryParse(segment, out var index) && index >= 0 && index < array.Count)
            {
                (node, type) = (array[index], type == null ? null : MessageScopeDeclarations.ElementTypeOf(type));
            }
            else return false;
        }

        return false;
    }

    /// <summary>
    /// The one field the site's slot may fill: the message, the field's pointer in it, the operation's route values (canonical JSON, names in
    /// lower case) and the server's own wording of where it goes (what the operation does, what it names, the field, and its object's name).
    /// </summary>
    public static SecretSlotTarget TargetOf(PlanOperationDto operation, PlanSecretSite site, Type messageType)
    {
        var routeValues = new JsonObject((operation.RouteValues ?? []).Select(p => KeyValuePair.Create(NameKey(p.Key), JsonSerializer.SerializeToNode(p.Value))));
        var field = MessageField(site);

        return new SecretSlotTarget(messageType.Name, field, CanonicalJson.Of(routeValues), BodyDigest(operation), Describe(operation, messageType, field));
    }

    /// <summary>
    /// The SHA-256 (hex) of the operation's whole body with every secret marker blanked: names upper-cased the way <see cref="PlanBodyNames"/>
    /// compares them, keys sorted. Any other change to the operation (a server URL, a host, a name, a scope) is another target, so a slot filled
    /// for one destination is never sent to another.
    /// </summary>
    public static string BodyDigest(PlanOperationDto operation) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalJson.Of(Normalized(BodyOf(operation)) ?? new JsonObject())))).ToLowerInvariant();

    /// <summary>
    /// The pointers of every secret field of the body that holds a value written out (not a marker, an empty text or the mask a read answers):
    /// a typed secret field, a field the resource type catalog marks secret inside a shaped object (an account's credentials, every text while its
    /// type is unknown), or any text inside an untyped secret field (a package store's secrets map).
    /// </summary>
    public static IReadOnlyList<string> LiteralSecretFields(PlanOperationDto operation, Type messageType)
    {
        var found = new List<string>();

        if (BodyOf(operation) is JsonObject body) CollectLiterals(body, messageType, BodyPointer, false, found);

        return found;
    }

    /// <summary>A copy of the operation with every secret marker in its body replaced by <see cref="Placeholder"/>.</summary>
    public static PlanOperationDto WithPlaceholders(PlanOperationDto operation) => WithBody(operation, (_, _) => JsonValue.Create(Placeholder));

    /// <summary>
    /// A copy of the operation with each secret marker in its body replaced by its value in <paramref name="values"/> (by operation pointer).
    /// </summary>
    public static PlanOperationDto WithValues(PlanOperationDto operation, IReadOnlyDictionary<string, string> values) => WithBody(operation, (pointer, marker) => values.TryGetValue(pointer, out var value) ? JsonValue.Create(value) : marker.DeepClone());

    /// <summary>
    /// A copy of <paramref name="operations"/> with the secret marker at each plan pointer (<c>/operations/0/body/password</c>) replaced by the
    /// reference to its slot: how a plan that asked for secrets is sent again once they are entered. A pointer that finds no marker is left as it is.
    /// </summary>
    public static List<PlanOperationDto> WithSlots(IReadOnlyList<PlanOperationDto> operations, IEnumerable<(string Path, string SlotId)> slots)
    {
        var byPointer = slots.Where(s => s.Path != null).GroupBy(s => s.Path).ToDictionary(g => g.Key, g => g.First().SlotId, StringComparer.Ordinal);

        return operations.Select((operation, index) => WithBody(operation, (pointer, marker) => byPointer.TryGetValue($"/operations/{index}{pointer}", out var slotId) ? SlotReference(slotId) : marker.DeepClone())).ToList();
    }

    // ── Scrubbing ───────────────────────────────────────────────────────────

    private const int MinScrubbedLength = 4;

    private const int MaxValueScannedWhole = 256;

    private const string Scrubbed = "***";

    /// <summary>
    /// <paramref name="text"/> with every secret in <paramref name="values"/> taken out, and every part of one at least four characters long: all
    /// of them for a value up to 256 characters, each line of a longer one (a key file, a kubeconfig).
    /// </summary>
    public static string Scrub(string text, IReadOnlyCollection<string> values)
    {
        if (string.IsNullOrEmpty(text) || values == null || values.Count == 0) return text;

        foreach (var part in values.SelectMany(PartsOf).Distinct().OrderByDescending(p => p.Length)) text = text.Replace(part, Scrubbed, StringComparison.Ordinal);

        return text;
    }

    private static IEnumerable<string> PartsOf(string value)
    {
        if (string.IsNullOrEmpty(value)) return [];

        if (value.Length > MaxValueScannedWhole) return value.Split('\n').Select(line => line.Trim()).Append(value).Where(part => part.Length >= MinScrubbedLength);

        return Enumerable.Range(MinScrubbedLength, Math.Max(0, value.Length - MinScrubbedLength + 1)).SelectMany(length => Enumerable.Range(0, value.Length - length + 1).Select(start => value.Substring(start, length)));
    }

    // ── Target ──────────────────────────────────────────────────────────────

    // The same folding OrdinalIgnoreCase compares with (simple upper-casing), so names PlanBodyNames lets through never collide here.
    private static string NameKey(string name) => name.ToUpperInvariant();

    private static JsonNode Normalized(JsonNode node) => node switch
    {
        JsonObject marker when IsSecret(marker) => null,
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(NameKey(p.Key), Normalized(p.Value)))),
        JsonArray array => new JsonArray(array.Select(Normalized).ToArray()),
        _ => node?.DeepClone()
    };

    // What the person is shown: what the operation does, what it names, the field and its object's name, then where the value goes.
    private static string Describe(PlanOperationDto operation, Type messageType, string field)
    {
        var names = (operation.RouteValues ?? []).Count == 0 ? string.Empty : $" ({string.Join(", ", operation.RouteValues.Select(p => $"{p.Key} {Clip(p.Value.GetRawText())}"))})";
        var owner = OwnerName(operation, field);
        var destinations = Destinations(BodyOf(operation), messageType);
        var where = destinations.Count == 0 ? string.Empty : $"; {string.Join(", ", destinations)}";

        return $"{MessageMetadata.SummaryOf(messageType)?.TrimEnd('.') ?? messageType.Name}{names}: {field.TrimStart('/')}{(owner == null ? string.Empty : $" of '{owner}'")}{where}";
    }

    // The name of the object the field sits on (a variable's name), when it has one.
    private static string OwnerName(PlanOperationDto operation, string field)
    {
        var parent = string.Join('/', field.Split('/')[..^1]);

        if (!PlanReferences.TryFind(BodyOf(operation), parent, out var owner) || owner is not JsonObject obj) return null;

        return obj.FirstOrDefault(p => string.Equals(p.Key, "name", StringComparison.OrdinalIgnoreCase)).Value is JsonValue name && name.TryGetValue<string>(out var text) ? text : null;
    }

    // Every text field of the body whose name says where something goes (a URL, a host, a server, an address, a name), outside secret fields.
    private static List<string> Destinations(JsonNode body, Type messageType)
    {
        var found = new List<string>();

        CollectDestinations(body, messageType, found);

        return found.Take(MaxDestinations).ToList();
    }

    private static void CollectDestinations(JsonNode node, Type type, List<string> found)
    {
        if (node is JsonArray array) foreach (var item in array) CollectDestinations(item, type == null ? null : MessageScopeDeclarations.ElementTypeOf(type), found);

        if (node is not JsonObject obj || IsSecret(obj)) return;

        foreach (var (name, value) in obj)
        {
            var property = SecretJson.PropertyOf(type, name);

            if (SecretJson.IsHidden(property, obj)) continue;

            if (DestinationName().IsMatch(name) && value is JsonValue text && text.TryGetValue<string>(out var destination) && !string.IsNullOrWhiteSpace(destination)) found.Add($"{name} {Clip(destination)}");
            else CollectDestinations(value, property?.PropertyType, found);
        }
    }

    private const int MaxDestinations = 8;

    private const int MaxDestinationLength = 120;

    private static string Clip(string text) => text.Length <= MaxDestinationLength ? text : text[..MaxDestinationLength] + "…";

    [GeneratedRegex("(url|uri|host|hostname|server|endpoint|address|name)$", RegexOptions.IgnoreCase)]
    private static partial Regex DestinationName();

    // ── Literals ────────────────────────────────────────────────────────────

    private static void CollectLiterals(JsonNode node, Type type, string pointer, bool inBlob, List<string> found)
    {
        if (node is JsonArray array)
        {
            for (var i = 0; i < array.Count; i++) CollectLiterals(array[i], type == null ? null : MessageScopeDeclarations.ElementTypeOf(type), $"{pointer}/{i}", inBlob, found);
            return;
        }

        if (node is not JsonObject obj || IsSecret(obj)) return;

        foreach (var (name, value) in obj) CollectLiteral(obj, name, value, type, $"{pointer}/{Escape(name)}", inBlob, found);
    }

    // Inside an untyped secret field (a store's secrets map) every text is taken as secret: nothing says which is not. An object the resource
    // type catalog shapes (an account's credentials) is secret field by field, as the catalog says for the message's type.
    private static void CollectLiteral(JsonObject owner, string name, JsonNode value, Type type, string pointer, bool inBlob, List<string> found)
    {
        var property = inBlob ? null : SecretJson.PropertyOf(type, name);

        if (ResourceTypeSubject.IsShaped(property) && value is JsonObject shaped)
        {
            CollectShaped(owner, type, property, shaped, pointer, found);
            return;
        }

        var secret = inBlob || SecretJson.IsHidden(property, owner);

        if (!secret) CollectLiterals(value, property?.PropertyType, pointer, false, found);
        else if (IsSecretContainer(property, value)) CollectLiterals(value, null, pointer, true, found);
        else if (IsWrittenOut(value, property)) found.Add(pointer);
    }

    // A secret field that is itself a map of secrets (a store's secrets): each of its members is a secret value of its own.
    private static bool IsSecretContainer(PropertyInfo property, JsonNode value) => property != null && property.PropertyType != typeof(string) && value is JsonObject obj && !IsSecret(obj);

    private static void CollectShaped(JsonObject owner, Type ownerType, PropertyInfo property, JsonObject shaped, string pointer, List<string> found)
    {
        foreach (var (member, value) in shaped)
        {
            if (value is JsonObject marker && IsSecret(marker)) continue;

            var secret = ResourceTypeSecrets.IsSecretMember(ownerType, owner, property, member);
            var at = $"{pointer}/{Escape(member)}";

            if (!secret) CollectLiterals(value, null, at, false, found);
            else if (IsWrittenOut(value, null)) found.Add(at);
        }
    }

    // In a secret field only a marker, nothing (null, empty), a read's mask or a step property's lone reference is no secret: any other text,
    // and any number, flag, object or list (whatever its shape, it was written out), is.
    private static bool IsWrittenOut(JsonNode value, PropertyInfo property) => value switch
    {
        null => false,
        JsonObject marker when IsSecret(marker) => false,
        JsonValue literal when literal.TryGetValue<string>(out var text) => !string.IsNullOrEmpty(text) && !ReadMasks.Contains(text) && !IsStepPropertyWithoutSecret(property, text),
        _ => true
    };

    // A secret step property may hold a #{Variable} reference (what its help asks for) or what a read answered (a masked map), neither a secret.
    private static bool IsStepPropertyWithoutSecret(PropertyInfo property, string text) => property?.IsDefined(typeof(SecretWhenKeyAttribute), true) == true && SecretActionProperties.HoldsNoSecret(text);

    private static readonly string[] ReadMasks = [MaskedSensitiveValues.Mask, EndpointSecretFields.MaskedValue];

    // ── Walking ─────────────────────────────────────────────────────────────

    private static PlanOperationDto WithBody(PlanOperationDto operation, Func<string, JsonObject, JsonNode> replace)
    {
        if (BodyOf(operation) is not { } body || !Find(operation).Any(IsInBody)) return operation;

        return new PlanOperationDto { Ref = operation.Ref, OperationId = operation.OperationId, RouteValues = operation.RouteValues, Body = JsonSerializer.SerializeToElement(Replaced(body, BodyPointer, replace)) };
    }

    private static JsonNode Replaced(JsonNode node, string pointer, Func<string, JsonObject, JsonNode> replace) => node switch
    {
        JsonObject marker when IsSecret(marker) => replace(pointer, marker),
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, Replaced(p.Value, $"{pointer}/{Escape(p.Key)}", replace)))),
        JsonArray array => new JsonArray(array.Select((item, i) => Replaced(item, $"{pointer}/{i}", replace)).ToArray()),
        _ => node?.DeepClone()
    };

    private static void Collect(JsonNode node, string pointer, List<PlanSecretSite> sites)
    {
        if (node is JsonObject marker && IsSecret(marker))
        {
            sites.Add(new PlanSecretSite(pointer, Text(marker[SecretProperty]), Text(marker[LabelProperty]), Text(marker[PurposeProperty])));
            return;
        }

        if (node is JsonObject obj) foreach (var (name, value) in obj) Collect(value, $"{pointer}/{Escape(name)}", sites);

        if (node is JsonArray array) for (var i = 0; i < array.Count; i++) Collect(array[i], $"{pointer}/{i}", sites);
    }

    private static JsonNode BodyOf(PlanOperationDto operation) => operation.Body is { ValueKind: JsonValueKind.Object } body ? JsonNode.Parse(body.GetRawText()) : null;

    private static string Text(JsonNode node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string Escape(string segment) => segment.Replace("~", "~0").Replace("/", "~1");

    private static string Unescape(string segment) => segment.Replace("~1", "/").Replace("~0", "~");
}
