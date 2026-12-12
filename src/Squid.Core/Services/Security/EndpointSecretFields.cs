using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Message.Attributes;

namespace Squid.Core.Services.Security;

/// <summary>
/// One mechanism for every secret inside a machine's endpoint JSON: a string property marked
/// <see cref="SecretFieldAttribute"/> on an endpoint type is protected at rest, unprotected where it is used and masked in API output.
/// A transport gets all three by marking its secret fields; nothing here names a transport.
/// </summary>
public static class EndpointSecretFields
{
    /// <summary>KDF scope of every endpoint secret; bound together with <see cref="EncryptionPurposes.EndpointSecret"/> in V3 AAD.</summary>
    public const int KdfScope = 0;

    internal static readonly EncryptionContext Context = new(EncryptionPurposes.EndpointSecret, KdfScope);

    public static void Protect(object endpoint, IAtRestSecretProtector protector) => Transform(endpoint, value => protector.Protect(value, Context));

    public static void Unprotect(object endpoint, IAtRestSecretProtector protector) => Transform(endpoint, value => protector.Unprotect(value, Context));

    /// <summary>What API output shows in place of a stored secret, so "is set" stays observable without the value. A client that echoes it back on a write means "keep the stored value".</summary>
    public const string MaskedValue = "********";

    private static readonly JsonSerializerOptions RewrapWriteOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Endpoint JSON with each stored secret replaced by <see cref="MaskedValue"/> (an absent or empty one stays as it is); JSON with no secret is returned as it came, byte for byte.</summary>
    public static string Mask(string endpointJson, Type endpointType)
    {
        if (string.IsNullOrEmpty(endpointJson) || endpointType == null) return endpointJson;

        JsonNode root;

        try { root = JsonNode.Parse(endpointJson); }
        catch (System.Text.Json.JsonException) { return null; }

        return root is JsonObject obj && MaskSecrets(obj, endpointType) ? obj.ToJsonString() : endpointJson;
    }

    /// <summary>
    /// Returns true when <paramref name="endpointJson"/> contains at least one non-empty secret field
    /// that is not already in the active envelope format and active key ID (zero cryptographic work).
    /// </summary>
    internal static bool HasNonCurrentSecret(string endpointJson, Type endpointType, IVariableEncryptionService encryptionService)
    {
        if (string.IsNullOrEmpty(endpointJson) || endpointType == null || !HasSecretField(endpointType))
            return false;

        JsonNode root;
        try { root = JsonNode.Parse(endpointJson); }
        catch (JsonException) { return false; }

        return root is JsonObject obj && ContainsNonCurrentSecret(obj, endpointType, encryptionService);
    }

    /// <summary>
    /// Re-encrypts any non-current secret fields inside <paramref name="endpointJson"/> under <see cref="Context"/>,
    /// leaving all non-secret fields intact. Returns <c>true</c> only when at least one secret field changed.
    /// </summary>
    internal static bool TryRewrap(string endpointJson, Type endpointType, IVariableEncryptionService encryptionService, out string updatedJson)
    {
        updatedJson = endpointJson;
        if (string.IsNullOrEmpty(endpointJson) || endpointType == null || !HasSecretField(endpointType))
            return false;

        JsonNode root;
        try { root = JsonNode.Parse(endpointJson); }
        catch (JsonException) { return false; }

        if (root is not JsonObject obj || !RewrapSecrets(obj, endpointType, encryptionService))
            return false;

        updatedJson = obj.ToJsonString(RewrapWriteOptions);
        return !string.Equals(updatedJson, endpointJson, StringComparison.Ordinal);
    }

    private static void Transform(object target, Func<string, string> transform)
    {
        if (target == null) return;

        foreach (var property in target.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanRead && p.GetIndexParameters().Length == 0))
        {
            if (IsSecret(property)) property.SetValue(target, transform((string)property.GetValue(target)));
            else if (IsNested(property.PropertyType)) Transform(property.GetValue(target), transform);
        }
    }

    /// <summary>After a merge: a secret still holding <see cref="MaskedValue"/> was echoed back by a client, so it takes the stored value (null when nothing is stored).</summary>
    public static void RestoreMasked(object merged, object stored)
    {
        if (merged == null) return;

        foreach (var property in merged.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanRead && p.GetIndexParameters().Length == 0))
        {
            var storedValue = stored == null ? null : property.GetValue(stored);

            if (IsSecret(property)) RestoreSecret(property, merged, storedValue);
            else if (IsNested(property.PropertyType)) RestoreMasked(property.GetValue(merged), storedValue);
        }
    }

    /// <summary>
    /// After a merge: a secret that kept its stored value (echoed back masked, or left out) while a property it is bound to (<see cref="SecretFieldAttribute.BoundTo"/>)
    /// changed would be sent, decrypted, to an address it was not entered for. Throws <see cref="Exceptions.EndpointSecretOriginChangedException"/> instead.
    /// </summary>
    public static void EnsureKeptSecretsStayAtTheirOrigin(object merged, object stored)
    {
        if (merged == null || stored == null) return;

        foreach (var property in merged.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanRead && p.GetIndexParameters().Length == 0))
        {
            if (IsSecret(property)) EnsureStaysAtItsOrigin(property, merged, stored);
            else if (IsNested(property.PropertyType)) EnsureKeptSecretsStayAtTheirOrigin(property.GetValue(merged), property.GetValue(stored));
        }
    }

    private static void EnsureStaysAtItsOrigin(PropertyInfo secret, object merged, object stored)
    {
        var storedSecret = (string)secret.GetValue(stored);

        if (string.IsNullOrEmpty(storedSecret) || !string.Equals((string)secret.GetValue(merged), storedSecret, StringComparison.Ordinal)) return;

        var changed = secret.GetCustomAttribute<SecretFieldAttribute>().BoundTo.Where(name => !SameOrigin(merged.GetType().GetProperty(name)?.GetValue(merged), stored.GetType().GetProperty(name)?.GetValue(stored))).ToList();

        if (changed.Count > 0)
            throw new Exceptions.EndpointSecretOriginChangedException(secret.Name, changed);
    }

    private static bool SameOrigin(object merged, object stored)
    {
        if (merged is not string mergedText || stored is not string storedText) return Equals(merged, stored);

        if (TryWebUri(mergedText, out var mergedUri) && TryWebUri(storedText, out var storedUri))
            return string.Equals(mergedUri.GetLeftPart(UriPartial.Authority), storedUri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);

        return string.Equals(mergedText.Trim(), storedText.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    // Only http(s) URLs compare by origin: "host:8080" also parses as an absolute URI (scheme "host") and must compare as text.
    private static bool TryWebUri(string text, out Uri uri) => Uri.TryCreate(text.Trim(), UriKind.Absolute, out uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static void RestoreSecret(PropertyInfo property, object merged, object storedValue)
    {
        if (SecretMasks.IsMask((string)property.GetValue(merged))) property.SetValue(merged, storedValue);
    }

    private static bool MaskSecrets(JsonObject node, Type type)
    {
        var removed = false;

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var key = node.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, property.Name, StringComparison.OrdinalIgnoreCase));

            if (key == null) continue;

            if (IsSecret(property)) removed |= MaskValue(node, key);
            else if (IsNested(property.PropertyType) && node[key] is JsonObject child) removed |= MaskSecrets(child, property.PropertyType);
        }

        return removed;
    }

    private static bool MaskValue(JsonObject node, string key)
    {
        if (node[key] is not JsonValue value || !value.TryGetValue<string>(out var text) || string.IsNullOrEmpty(text)) return false;

        node[key] = MaskedValue;

        return true;
    }

    private static bool ContainsNonCurrentSecret(JsonObject node, Type type, IVariableEncryptionService encryptionService)
    {
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var key = node.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, property.Name, StringComparison.OrdinalIgnoreCase));
            if (key == null) continue;

            if (IsSecret(property))
            {
                if (node[key] is JsonValue value && value.TryGetValue<string>(out var text)
                    && !string.IsNullOrEmpty(text)
                    && !encryptionService.IsCurrentFormatAndKey(text))
                    return true;
            }
            else if (IsNested(property.PropertyType) && node[key] is JsonObject child)
            {
                if (ContainsNonCurrentSecret(child, property.PropertyType, encryptionService))
                    return true;
            }
        }

        return false;
    }

    private static bool RewrapSecrets(JsonObject node, Type type, IVariableEncryptionService encryptionService)
    {
        var changed = false;

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var key = node.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, property.Name, StringComparison.OrdinalIgnoreCase));
            if (key == null) continue;

            if (IsSecret(property))
            {
                if (node[key] is JsonValue value && value.TryGetValue<string>(out var text)
                    && !string.IsNullOrEmpty(text)
                    && !encryptionService.IsCurrentFormatAndKey(text))
                {
                    var plain = encryptionService.Decrypt(text, Context);
                    var next = encryptionService.Encrypt(plain, Context);
                    if (!string.Equals(text, next, StringComparison.Ordinal))
                    {
                        node[key] = next;
                        changed = true;
                    }
                }
            }
            else if (IsNested(property.PropertyType) && node[key] is JsonObject child)
            {
                changed |= RewrapSecrets(child, property.PropertyType, encryptionService);
            }
        }

        return changed;
    }

    private static readonly ConcurrentDictionary<Type, bool> SecretFieldPresenceCache = new();

    internal static bool HasSecretField(Type type)
    {
        if (type == null) return false;

        return SecretFieldPresenceCache.GetOrAdd(type, static candidate =>
        {
            foreach (var property in candidate.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (IsSecret(property)) return true;
                if (IsNested(property.PropertyType) && HasSecretField(property.PropertyType)) return true;
            }

            return false;
        });
    }

    private static bool IsSecret(PropertyInfo property) => property.PropertyType == typeof(string) && property.CanWrite && property.IsDefined(typeof(SecretFieldAttribute), true);

    private static bool IsNested(Type type) => type.IsClass && type != typeof(string) && !typeof(IEnumerable).IsAssignableFrom(type);
}
