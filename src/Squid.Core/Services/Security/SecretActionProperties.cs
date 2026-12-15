using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentValidation;
using FluentValidation.Results;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using Squid.Message.Models.Deployments.Process;

namespace Squid.Core.Services.Security;

/// <summary>
/// One mechanism for every secret step property, driven only by the action type catalog: a key some <see cref="PropertySpec"/> marks
/// <see cref="PropertySpec.Secret"/> is stored encrypted (<see cref="Protect"/>), decrypted for the deployment that runs it (<see cref="Unprotect"/>)
/// and read back masked (<see cref="Mask"/>). A client that sends the mask back means "keep the stored value". Secrecy is a property of the key:
/// keys are namespaced by their step type, and a guard test pins that no two specs disagree on one, so it holds whatever type a step names (an alias
/// the UI still sends included). The protector is only built when a secret is there, so a server without a master key still reads and writes
/// steps that hold none. A JSON secret that is a map of names to values (a Kubernetes Secret's data) is masked value by value, so a reader
/// still sees the names; each masked value sent back keeps the stored value of the same name.
/// </summary>
public static partial class SecretActionProperties
{
    /// <summary>KDF scope of every secret step property; bound together with <see cref="EncryptionPurposes.StepProperty"/> in V3 AAD.</summary>
    public const int KdfScope = 0;

    internal static readonly EncryptionContext Context = new(EncryptionPurposes.StepProperty, KdfScope);

    /// <summary>What a read shows in place of a stored secret: the endpoint secrets' mask, which plans already take as "not a value".</summary>
    public const string MaskedValue = EndpointSecretFields.MaskedValue;

    private static readonly IReadOnlyDictionary<string, PropertySpec> Secrets = DiscoverSecrets();

    private static readonly JsonSerializerOptions WriteOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Every secret key of the catalog.</summary>
    public static IEnumerable<string> Keys => Secrets.Keys;

    public static bool IsSecret(string key) => !string.IsNullOrEmpty(key) && Secrets.ContainsKey(key);

    // ── Write ───────────────────────────────────────────────────────────────

    /// <summary>
    /// The properties to store: each secret holding the mask takes its stored value as stored (that of the same key, else that of the only stored
    /// secret of the same name the write no longer sends, as when a step moves a password between its web site and web application keys), and is
    /// left out when there is none; each masked value of a secret map takes the stored value of the same name (empty when there is none); a value
    /// that holds no secret (empty, a lone <c>#{Variable}</c> reference, a map of those) is stored as it came; every other secret is encrypted. A
    /// value that already looks encrypted is refused: a client never reads one, so it can only be an attempt to plant an envelope.
    /// <paramref name="stored"/> holds the action's properties as stored (encrypted, or plain from before).
    /// </summary>
    public static List<DeploymentActionProperty> Protect(IReadOnlyList<DeploymentActionProperty> incoming, IReadOnlyList<DeploymentActionProperty> stored, Lazy<IAtRestSecretProtector> protector)
    {
        var sent = (incoming ?? []).Where(p => p != null).ToList();
        var unclaimed = (stored ?? []).Where(p => IsSecret(p.PropertyName) && !sent.Any(i => SameKey(i.PropertyName, p.PropertyName))).ToList();
        var result = new List<DeploymentActionProperty>();

        foreach (var property in sent)
        {
            if (IsSecret(property.PropertyName) && !TryPrepareSecret(property, stored ?? [], unclaimed, protector)) continue;

            result.Add(property);
        }

        return result;
    }

    private static bool TryPrepareSecret(DeploymentActionProperty property, IReadOnlyList<DeploymentActionProperty> stored, List<DeploymentActionProperty> unclaimed, Lazy<IAtRestSecretProtector> protector)
    {
        EnsureNotAnEnvelope(property);

        var own = stored.FirstOrDefault(p => SameKey(p.PropertyName, property.PropertyName));

        if (SecretMasks.IsMask(property.PropertyValue) && !TryRestore(property, own ?? OnlySameNamed(unclaimed, property.PropertyName), unclaimed)) return false;

        if (HoldsNoValue(property.PropertyValue) || LooksEncrypted(property.PropertyValue)) return true;

        property.PropertyValue = protector.Value.Protect(WithStoredMapValues(property.PropertyValue, () => own == null ? null : Plain(own.PropertyValue, protector)), Context);

        return true;
    }

    // Only what the client sent: a restored stored value is an envelope the server wrote (a plain one from before is encrypted now).
    private static void EnsureNotAnEnvelope(DeploymentActionProperty property)
    {
        if (!LooksEncrypted(property.PropertyValue)) return;

        throw new ValidationException([new ValidationFailure("PropertyValue", $"{property.PropertyName} holds what looks like an encrypted value; send the value itself.")]);
    }

    private static bool TryRestore(DeploymentActionProperty property, DeploymentActionProperty source, List<DeploymentActionProperty> unclaimed)
    {
        if (source == null) return false;

        unclaimed.Remove(source);
        property.PropertyValue = source.PropertyValue;

        return true;
    }

    private static DeploymentActionProperty OnlySameNamed(List<DeploymentActionProperty> unclaimed, string key)
    {
        var named = unclaimed.Where(p => string.Equals(NameOf(p.PropertyName), NameOf(key), StringComparison.OrdinalIgnoreCase)).ToList();

        return named.Count == 1 ? named[0] : null;
    }

    // A map sent back with masked values: each takes the stored value of the same name. Anything else is written as it came.
    private static string WithStoredMapValues(string value, Func<string> storedPlain)
    {
        if (!TryParseMap(value, out var root, out var entries) || !entries.Any(e => e.Value == MaskedValue)) return value;

        var stored = TryParseMap(storedPlain(), out _, out var storedEntries) ? storedEntries.GroupBy(e => e.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Value, StringComparer.Ordinal) : [];

        foreach (var entry in entries.Where(e => e.Value == MaskedValue)) entry.Owner[entry.Member] = stored.GetValueOrDefault(entry.Name) ?? string.Empty;

        return root.ToJsonString(WriteOptions);
    }

    // ── Read ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Each secret value replaced by <see cref="MaskedValue"/>: an empty one stays empty and a lone <c>#{Variable}</c> reference is shown (it is no
    /// secret, and says which variable the step uses); a secret map keeps its names and references and masks its values. Only an encrypted map is
    /// decrypted to find its names, and one that does not decrypt (another key, none configured) reads as the mask.
    /// </summary>
    public static void Mask(IEnumerable<DeploymentActionPropertyDto> properties, Lazy<IAtRestSecretProtector> protector)
    {
        foreach (var property in (properties ?? []).Where(p => p != null && IsSecret(p.PropertyName) && !string.IsNullOrEmpty(p.PropertyValue)))
            property.PropertyValue = Masked(Secrets[property.PropertyName], property.PropertyValue, protector);
    }

    /// <summary>Each encrypted secret decrypted, for the deployment that runs it and nothing else (a plain value passes through as it is).</summary>
    public static void Unprotect(IEnumerable<DeploymentActionPropertyDto> properties, Lazy<IAtRestSecretProtector> protector)
    {
        foreach (var property in (properties ?? []).Where(p => p != null && IsSecret(p.PropertyName) && LooksEncrypted(p.PropertyValue)))
            property.PropertyValue = protector.Value.Unprotect(property.PropertyValue, Context);
    }

    private static string Masked(PropertySpec spec, string stored, Lazy<IAtRestSecretProtector> protector)
    {
        if (LooksEncrypted(stored) && spec.Type != ActionPropertyType.Json) return MaskedValue;

        var plain = LooksEncrypted(stored) ? TryPlain(stored, protector) : stored;

        if (plain == null) return MaskedValue;

        if (LoneReference().IsMatch(plain)) return plain;

        if (spec.Type != ActionPropertyType.Json || !TryParseMap(plain, out var root, out var entries)) return MaskedValue;

        foreach (var entry in entries.Where(e => !HoldsNoValue(e.Value))) entry.Owner[entry.Member] = MaskedValue;

        return root.ToJsonString(WriteOptions);
    }

    private static string TryPlain(string stored, Lazy<IAtRestSecretProtector> protector)
    {
        try
        {
            return Plain(stored, protector);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "A secret step property could not be decrypted to mask its names; it reads as masked");

            return null;
        }
    }

    private static string Plain(string stored, Lazy<IAtRestSecretProtector> protector) => LooksEncrypted(stored) ? protector.Value.Unprotect(stored, Context) : stored;

    /// <summary>Whether a value is an at-rest envelope: both envelope versions start with this prefix.</summary>
    public static bool LooksEncrypted(string value) => value?.StartsWith(EnvelopePrefix, StringComparison.Ordinal) == true;

    private const string EnvelopePrefix = "SQUID_ENCRYPTED";

    // Nothing worth encrypting: empty, a lone #{Variable} reference, or a map of those (a mask is handled before this is asked).
    private static bool HoldsNoValue(string value)
    {
        if (string.IsNullOrEmpty(value) || LoneReference().IsMatch(value)) return true;

        return TryParseMap(value, out _, out var entries) && entries.All(e => string.IsNullOrEmpty(e.Value) || LoneReference().IsMatch(e.Value));
    }

    // ── Plans ───────────────────────────────────────────────────────────────

    /// <summary>Whether a value written into a secret step property carries no secret: empty, the mask, one <c>#{Variable}</c> reference, or a map of those.</summary>
    public static bool HoldsNoSecret(string value)
    {
        if (IsNoValue(value)) return true;

        return TryParseMap(value, out _, out var entries) && entries.All(e => IsNoValue(e.Value));
    }

    private static bool IsNoValue(string value) => string.IsNullOrEmpty(value) || SecretMasks.IsMask(value) || LoneReference().IsMatch(value);

    [GeneratedRegex(@"^\s*#\{[^{}]+\}\s*$")]
    private static partial Regex LoneReference();

    // ── Maps ────────────────────────────────────────────────────────────────

    private sealed record MapEntry(JsonObject Owner, string Member, string Name, string Value);

    // A map of names to text: an object of strings ({"TOKEN": "…"}) or an array of {Key, Value} objects (either case), the shapes the Kubernetes readers take.
    private static bool TryParseMap(string value, out JsonNode root, out List<MapEntry> entries)
    {
        (root, entries) = (null, null);

        if (string.IsNullOrWhiteSpace(value)) return false;

        try { root = JsonNode.Parse(value); }
        catch (JsonException) { return false; }

        entries = root switch
        {
            JsonObject obj => ObjectEntries(obj),
            JsonArray array => ArrayEntries(array),
            _ => null
        };

        return entries != null;
    }

    private static List<MapEntry> ObjectEntries(JsonObject obj)
    {
        var entries = obj.Select(p => TextOf(p.Value, out var text) ? new MapEntry(obj, p.Key, p.Key, text) : null).ToList();

        return entries.Contains(null) ? null : entries;
    }

    private static List<MapEntry> ArrayEntries(JsonArray array)
    {
        var entries = array.Select(item => item is JsonObject obj ? ArrayEntry(obj) : null).ToList();

        return entries.Contains(null) ? null : entries;
    }

    private static MapEntry ArrayEntry(JsonObject item)
    {
        var key = item.FirstOrDefault(p => string.Equals(p.Key, "Key", StringComparison.OrdinalIgnoreCase));
        var value = item.FirstOrDefault(p => string.Equals(p.Key, "Value", StringComparison.OrdinalIgnoreCase));

        if (key.Key == null || value.Key == null || !TextOf(key.Value, out var name) || name == null || !TextOf(value.Value, out var text)) return null;

        return new MapEntry(item, value.Key, name, text);
    }

    private static bool TextOf(JsonNode node, out string text)
    {
        text = null;

        return node == null || (node is JsonValue value && value.TryGetValue(out text));
    }

    // ── Keys ────────────────────────────────────────────────────────────────

    private static bool SameKey(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string NameOf(string key) => key?[(key.LastIndexOf('.') + 1)..];

    // Every descriptor of this assembly, found the way the catalog's guard tests find them: the secret keys are the catalog's, never a list of their own.
    private static IReadOnlyDictionary<string, PropertySpec> DiscoverSecrets() => typeof(IActionTypeDescriptor).Assembly.GetTypes()
        .Where(t => t is { IsAbstract: false, IsInterface: false } && typeof(IActionTypeDescriptor).IsAssignableFrom(t) && t.GetConstructor(Type.EmptyTypes) != null)
        .SelectMany(t => ((IActionTypeDescriptor)Activator.CreateInstance(t)).Spec.Properties ?? [])
        .Where(p => p.Secret)
        .GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
}
