using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;
using Squid.Message.Attributes;

namespace Squid.Core.Services.Idempotency;

/// <summary>
/// The two JSON shapes idempotency needs. A request is hashed over every public readable property, including <c>[JsonIgnore]</c> ones (a route id
/// such as <c>UserId</c> is ignored in the body yet decides what the request acts on). A response is stored with every <see cref="SecretFieldAttribute"/>
/// property left out, so the table never holds a key or password; it replays with those properties empty. Streams, async sequences, uploaded
/// files and delegates are skipped in both.
/// </summary>
public static class IdempotencyJson
{
    private const string IgnoredPropertyPrefix = "~";

    public static readonly JsonSerializerOptions RequestOptions = Options(IncludeIgnoredProperties, SkipUnserializable);

    public static readonly JsonSerializerOptions ResponseOptions = Options(OmitSecrets, SkipUnserializable);

    public static string SerializeRequest(object message) => JsonSerializer.Serialize(message, message.GetType(), RequestOptions);

    public static string SerializeResponse(object response) => response == null ? null : JsonSerializer.Serialize(response, response.GetType(), ResponseOptions);

    public static object DeserializeResponse(string json, Type type) => json == null || type == null ? null : JsonSerializer.Deserialize(json, type, ResponseOptions);

    /// <summary>The name a stored response type is written under and resolved by: the full type name and the assembly, without a version.</summary>
    public static string TypeName(Type type) => type == null ? null : $"{type.FullName}, {type.Assembly.GetName().Name}";

    public static Type ResolveType(string typeName) => typeName == null ? null : Type.GetType(typeName, throwOnError: false);

    private static JsonSerializerOptions Options(params Action<JsonTypeInfo>[] modifiers)
    {
        var resolver = new DefaultJsonTypeInfoResolver();

        foreach (var modifier in modifiers) resolver.Modifiers.Add(modifier);

        return new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = resolver, ReferenceHandler = ReferenceHandler.IgnoreCycles };
    }

    private static void IncludeIgnoredProperties(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object) return;

        foreach (var property in AlwaysIgnoredProperties(typeInfo.Type)) typeInfo.Properties.Add(Included(typeInfo, property));
    }

    private static IEnumerable<PropertyInfo> AlwaysIgnoredProperties(Type type) => type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanRead && p.GetIndexParameters().Length == 0 && p.GetCustomAttribute<JsonIgnoreAttribute>() is { Condition: JsonIgnoreCondition.Always });

    private static JsonPropertyInfo Included(JsonTypeInfo typeInfo, PropertyInfo property)
    {
        var info = typeInfo.CreateJsonPropertyInfo(property.PropertyType, IgnoredPropertyPrefix + property.Name);

        info.Get = property.GetValue;
        info.AttributeProvider = property;

        return info;
    }

    private static void OmitSecrets(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object) return;

        foreach (var property in typeInfo.Properties.Where(IsSecret)) property.ShouldSerialize = static (_, _) => false;
    }

    private static bool IsSecret(JsonPropertyInfo property) => property.AttributeProvider?.IsDefined(typeof(SecretFieldAttribute), true) == true;

    private static void SkipUnserializable(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object) return;

        foreach (var property in typeInfo.Properties.Where(p => IsUnserializable(p.PropertyType)).ToList()) typeInfo.Properties.Remove(property);
    }

    private static bool IsUnserializable(Type type) => typeof(Stream).IsAssignableFrom(type) || typeof(IFormFile).IsAssignableFrom(type) || typeof(Delegate).IsAssignableFrom(type) || IsAsyncSequence(type);

    private static bool IsAsyncSequence(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>) || type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>));
}
