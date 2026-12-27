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
    /// A resolver modifier for every answer to an AI agent (REST and MCP alike): each secret is masked as it is written, by the same markers as
    /// <see cref="Masked"/>, while a <see cref="DeliveredToCallerAttribute"/> value (the caller needs it to act) is written as it is. A masked text
    /// reads as <see cref="EndpointSecretFields.MaskedValue"/> (an empty one stays empty, so "is set" stays observable, and one a read already
    /// masked keeps that mask, which every save path takes back as "keep": <see cref="SecretMasks"/>); any other masked value is
    /// left out. A step property that holds no secret (empty, already masked, a lone <c>#{Variable}</c> reference, a map of those) is written as it
    /// is, so its names still read. It follows the runtime type, so an <c>object</c> property (an applied plan's operation data) is masked as its
    /// own type. Reading JSON is unchanged.
    /// </summary>
    public static void MaskForAgents(JsonTypeInfo typeInfo) => HideSecrets(typeInfo, maskText: true);

    /// <summary>
    /// A resolver modifier for what a plan keeps of an applied operation's result for later operations to refer to: each secret
    /// <see cref="MaskForAgents"/> would mask is left out instead, so a reference can never copy one (a mask included) into another operation.
    /// </summary>
    public static void WithholdForReferences(JsonTypeInfo typeInfo) => HideSecrets(typeInfo, maskText: false);

    private static void HideSecrets(JsonTypeInfo typeInfo, bool maskText)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object) return;

        foreach (var property in typeInfo.Properties) HideWhenSecret(property, typeInfo.Type, maskText);
    }

    private static void HideWhenSecret(JsonPropertyInfo property, Type owner, bool maskText)
    {
        if (property.AttributeProvider is not PropertyInfo info || SecretOnOwner(info, owner) is not { } isSecretOn) return;

        if (maskText && property.PropertyType == typeof(string)) MaskText(property, isSecretOn);
        else LeaveOut(property, isSecretOn);
    }

    /// <summary>
    /// Whether the JSON <paramref name="pointer"/> into a value of <paramref name="type"/> lands on, or inside, a property that is always a
    /// secret (<see cref="SecretFieldAttribute"/>, not <see cref="DeliveredToCallerAttribute"/>), as far as the declared types tell. A secret
    /// only some objects hold (<see cref="SecretWhenAttribute"/>, a secret step property) is found once the value exists.
    /// </summary>
    public static bool IsDeclaredSecretAt(Type type, string pointer)
    {
        foreach (var segment in (pointer ?? string.Empty).Split('/').Skip(1).Select(s => s.Replace("~1", "/").Replace("~0", "~")))
        {
            if (type == null || type == typeof(object)) return false;

            if (MessageScopeDeclarations.ElementTypeOf(type) is { } element && type != typeof(string)) { type = element; continue; }

            var property = PropertyOf(type, segment);

            if (property == null) return false;

            if (IsSecret(property) && !property.IsDefined(typeof(DeliveredToCallerAttribute), true)) return true;

            type = property.PropertyType;
        }

        return false;
    }

    private static void MaskText(JsonPropertyInfo property, Func<object, object, bool> isSecretOn)
    {
        var get = property.Get;

        property.Get = owner =>
        {
            var value = get?.Invoke(owner);

            return value is string { Length: > 0 } text && !SecretMasks.IsMask(text) && isSecretOn(owner, text) ? EndpointSecretFields.MaskedValue : value;
        };
    }

    private static void LeaveOut(JsonPropertyInfo property, Func<object, object, bool> isSecretOn)
    {
        var shouldSerialize = property.ShouldSerialize;

        property.ShouldSerialize = (owner, value) => (value == null || !isSecretOn(owner, value)) && (shouldSerialize?.Invoke(owner, value) ?? true);
    }

    // When the property's value is a secret on its owner object; null when it never is, or the caller is meant to hold it.
    private static Func<object, object, bool> SecretOnOwner(PropertyInfo property, Type owner)
    {
        if (IsSecret(property)) return property.IsDefined(typeof(DeliveredToCallerAttribute), true) ? null : static (_, _) => true;

        if (property.GetCustomAttribute<SecretWhenAttribute>() is { } when && owner.GetProperty(when.FlagProperty) is { } flag) return (o, _) => flag.GetValue(o) is true;

        if (property.GetCustomAttribute<SecretWhenKeyAttribute>() is { } byKey && owner.GetProperty(byKey.KeyProperty) is { } key) return (o, value) => SecretActionProperties.IsSecret(key.GetValue(o) as string) && !SecretActionProperties.HoldsNoSecret(value as string);

        return null;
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

    // A value that is a secret only where its object's flag is set (a sensitive variable's value). The flag is read under the owner's JSON name for it; one that is left out has the
    // value the type gives it, which is what the request binds to.
    private static bool IsSecretOn(PropertyInfo property, JsonObject owner)
    {
        if (owner == null || property?.GetCustomAttribute<SecretWhenAttribute>() is not { } when) return false;

        if (!owner.Any(p => string.Equals(p.Key, when.FlagProperty, StringComparison.OrdinalIgnoreCase))) return IsSetByDefault(property.ReflectedType, when.FlagProperty);

        var flag = owner.FirstOrDefault(p => string.Equals(p.Key, when.FlagProperty, StringComparison.OrdinalIgnoreCase)).Value;

        return flag is JsonValue value && value.TryGetValue<bool>(out var set) && set;
    }

    private static bool IsSetByDefault(Type owner, string flagProperty) => owner?.GetConstructor(Type.EmptyTypes) != null && owner.GetProperty(flagProperty)?.GetValue(Activator.CreateInstance(owner)) is true;

    // A step property's value, a secret where the action type catalog marks its key Secret. The key is read under the owner's JSON name for it.
    private static bool IsSecretKeyOn(PropertyInfo property, JsonObject owner)
    {
        if (owner == null || property?.GetCustomAttribute<SecretWhenKeyAttribute>() is not { } when) return false;

        var key = owner.FirstOrDefault(p => string.Equals(p.Key, when.KeyProperty, StringComparison.OrdinalIgnoreCase)).Value;

        return key is JsonValue value && value.TryGetValue<string>(out var name) && SecretActionProperties.IsSecret(name);
    }
}
