using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Attributes;

namespace Squid.Core.Services.Security;

/// <summary>
/// The one way a message or response is written as JSON outside the caller's own answer (an idempotency record, a plan's current side, a log
/// line) without its secrets: <see cref="OmitSecretFields"/> leaves every <see cref="SecretFieldAttribute"/> property out as it is serialized,
/// and <see cref="Masked"/> nulls a <see cref="SecretWhenAttribute"/> property on each object whose flag is true and a
/// <see cref="SecretWhenKeyAttribute"/> property on each object whose key is a secret step property. Both follow the declared types down through
/// nested objects and collections.
/// </summary>
public static class SecretJson
{
    /// <summary><paramref name="value"/> serialized with <paramref name="options"/> (which carry <see cref="OmitSecretFields"/>) and then masked by its own type.</summary>
    public static JsonNode Redact(object value, JsonSerializerOptions options) => value == null ? null : Masked(JsonSerializer.SerializeToNode(value, value.GetType(), options), value.GetType());

    /// <summary>A resolver modifier that never writes a <see cref="SecretFieldAttribute"/> property.</summary>
    public static void OmitSecretFields(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object) return;

        foreach (var property in typeInfo.Properties.Where(p => IsSecret(p.AttributeProvider))) property.ShouldSerialize = static (_, _) => false;
    }

    /// <summary>
    /// A copy of <paramref name="node"/> with the value of every secret field (as declared on <paramref name="type"/>) replaced by null: a
    /// <see cref="SecretFieldAttribute"/> field always, a <see cref="SecretWhenAttribute"/> field on each object whose flag is true, a
    /// <see cref="SecretWhenKeyAttribute"/> field on each object whose key is a secret step property.
    /// </summary>
    public static JsonNode Masked(JsonNode node, Type type) => node switch
    {
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, IsHidden(PropertyOf(type, p.Key), obj) ? null : Masked(p.Value, PropertyOf(type, p.Key)?.PropertyType)))),
        JsonArray array => new JsonArray(array.Select(item => Masked(item, type == null ? null : MessageScopeDeclarations.ElementTypeOf(type))).ToArray()),
        _ => node?.DeepClone()
    };

    /// <summary>The property of <paramref name="type"/> written under <paramref name="jsonName"/>, matched without regard to case.</summary>
    public static PropertyInfo PropertyOf(Type type, string jsonName) => type == null ? null : MessageScopeDeclarations.ScannableProperties(type).FirstOrDefault(p => string.Equals(p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? p.Name, jsonName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether <paramref name="property"/> is a secret on <paramref name="owner"/>: always for <see cref="SecretFieldAttribute"/>, when the owner's
    /// flag is set for <see cref="SecretWhenAttribute"/>, when the owner's key is a secret step property for <see cref="SecretWhenKeyAttribute"/>.
    /// </summary>
    public static bool IsHidden(PropertyInfo property, JsonObject owner) => IsSecret(property) || IsSecretOn(property, owner) || IsSecretKeyOn(property, owner);

    private static bool IsSecret(ICustomAttributeProvider member) => member?.IsDefined(typeof(SecretFieldAttribute), true) == true;

    // A value that is a secret only where its object's flag is set (a sensitive variable's value). The flag is read under the owner's JSON name for it.
    private static bool IsSecretOn(PropertyInfo property, JsonObject owner)
    {
        if (owner == null || property?.GetCustomAttribute<SecretWhenAttribute>() is not { } when) return false;

        var flag = owner.FirstOrDefault(p => string.Equals(p.Key, when.FlagProperty, StringComparison.OrdinalIgnoreCase)).Value;

        return flag is JsonValue value && value.TryGetValue<bool>(out var set) && set;
    }

    // A step property's value, a secret where the action type catalog marks its key Secret. The key is read under the owner's JSON name for it.
    private static bool IsSecretKeyOn(PropertyInfo property, JsonObject owner)
    {
        if (owner == null || property?.GetCustomAttribute<SecretWhenKeyAttribute>() is not { } when) return false;

        var key = owner.FirstOrDefault(p => string.Equals(p.Key, when.KeyProperty, StringComparison.OrdinalIgnoreCase)).Value;

        return key is JsonValue value && value.TryGetValue<string>(out var name) && SecretActionProperties.IsSecret(name);
    }
}
