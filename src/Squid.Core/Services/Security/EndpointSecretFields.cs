using System.Collections;
using System.Reflection;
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
    /// <summary>KDF scope of every endpoint secret; the envelope carries a random salt, so it only has to agree between write and read.</summary>
    public const int KdfScope = 0;

    public static void Protect(object endpoint, IAtRestSecretProtector protector) => Transform(endpoint, value => protector.Protect(value, KdfScope));

    public static void Unprotect(object endpoint, IAtRestSecretProtector protector) => Transform(endpoint, value => protector.Unprotect(value, KdfScope));

    /// <summary>What API output shows in place of a stored secret, so "is set" stays observable without the value. A client that echoes it back on a write means "keep the stored value".</summary>
    public const string MaskedValue = "********";

    /// <summary>Endpoint JSON with each stored secret replaced by <see cref="MaskedValue"/> (an absent or empty one stays as it is); JSON with no secret is returned as it came, byte for byte.</summary>
    public static string Mask(string endpointJson, Type endpointType)
    {
        if (string.IsNullOrEmpty(endpointJson) || endpointType == null) return endpointJson;

        JsonNode root;

        try { root = JsonNode.Parse(endpointJson); }
        catch (System.Text.Json.JsonException) { return null; }

        return root is JsonObject obj && MaskSecrets(obj, endpointType) ? obj.ToJsonString() : endpointJson;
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

    private static void RestoreSecret(PropertyInfo property, object merged, object storedValue)
    {
        if ((string)property.GetValue(merged) == MaskedValue) property.SetValue(merged, storedValue);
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

    private static bool IsSecret(PropertyInfo property) => property.PropertyType == typeof(string) && property.CanWrite && property.IsDefined(typeof(SecretFieldAttribute), true);

    private static bool IsNested(Type type) => type.IsClass && type != typeof(string) && !typeof(IEnumerable).IsAssignableFrom(type);
}
