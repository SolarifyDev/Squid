using System.Collections;
using System.Reflection;
using System.Text.Json.Nodes;
using Squid.Message.Attributes;

namespace Squid.Core.Services.Security;

/// <summary>
/// One mechanism for every secret inside a machine's endpoint JSON: a string property marked
/// <see cref="SecretFieldAttribute"/> on an endpoint type is protected at rest, unprotected where it is used and left out of API output.
/// A transport gets all three by marking its secret fields; nothing here names a transport.
/// </summary>
public static class EndpointSecretFields
{
    /// <summary>KDF scope of every endpoint secret; the envelope carries a random salt, so it only has to agree between write and read.</summary>
    public const int KdfScope = 0;

    public static void Protect(object endpoint, IAtRestSecretProtector protector) => Transform(endpoint, value => protector.Protect(value, KdfScope));

    public static void Unprotect(object endpoint, IAtRestSecretProtector protector) => Transform(endpoint, value => protector.Unprotect(value, KdfScope));

    /// <summary>Endpoint JSON without its secret fields; JSON with none is returned as it came, byte for byte.</summary>
    public static string Mask(string endpointJson, Type endpointType)
    {
        if (string.IsNullOrEmpty(endpointJson) || endpointType == null) return endpointJson;

        JsonNode root;

        try { root = JsonNode.Parse(endpointJson); }
        catch (System.Text.Json.JsonException) { return null; }

        return root is JsonObject obj && RemoveSecrets(obj, endpointType) ? obj.ToJsonString() : endpointJson;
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

    private static bool RemoveSecrets(JsonObject node, Type type)
    {
        var removed = false;

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var key = node.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, property.Name, StringComparison.OrdinalIgnoreCase));

            if (key == null) continue;

            if (IsSecret(property)) removed |= node.Remove(key);
            else if (IsNested(property.PropertyType) && node[key] is JsonObject child) removed |= RemoveSecrets(child, property.PropertyType);
        }

        return removed;
    }

    private static bool IsSecret(PropertyInfo property) => property.PropertyType == typeof(string) && property.CanWrite && property.IsDefined(typeof(SecretFieldAttribute), true);

    private static bool IsNested(Type type) => type.IsClass && type != typeof(string) && !typeof(IEnumerable).IsAssignableFrom(type);
}
