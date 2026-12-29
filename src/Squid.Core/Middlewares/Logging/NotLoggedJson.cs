using System.Collections;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization.Metadata;
using Squid.Message.Attributes;

namespace Squid.Core.Middlewares.Logging;

/// <summary>
/// A resolver modifier for what is written to the log: each <see cref="NotLoggedAttribute"/> property is written as a short note of its size instead of its value
/// (<c>[not logged, 1234 characters]</c>, <c>[not logged, 3 items]</c>), with the SHA-256 of a text where the attribute asks for it, and left out when it is null. A <see cref="NotLoggedWhenKeyAttribute"/> property only on an object with one of its keys. It follows the declared types down through nested objects and collections.
/// </summary>
public static class NotLoggedJson
{
    public static void ReplaceWithSize(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object) return;

        foreach (var property in typeInfo.Properties.ToList())
        {
            if (AttributeOf<NotLoggedAttribute>(property) is { } always) Replace(typeInfo, property, always.WithSha256);
            else if (AttributeOf<NotLoggedWhenKeyAttribute>(property) is { } byKey) ReplaceWhenKey(typeInfo.Type, property, byKey);
        }
    }

    public static string Note(object value, bool withSha256 = false) => value switch
    {
        null => null,
        string text when withSha256 => $"[not logged, {text.Length} characters, SHA-256 {Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()}]",
        string text => $"[not logged, {text.Length} characters]",
        ICollection collection => $"[not logged, {collection.Count} items]",
        _ => "[not logged]"
    };

    private static T AttributeOf<T>(JsonPropertyInfo property) where T : Attribute => property.AttributeProvider?.GetCustomAttributes(typeof(T), true).FirstOrDefault() as T;

    // The note is text whatever the property's own type is, so the property is swapped for a string one of the same name, in the same place.
    private static void Replace(JsonTypeInfo typeInfo, JsonPropertyInfo original, bool withSha256)
    {
        var note = typeInfo.CreateJsonPropertyInfo(typeof(string), original.Name);
        var read = original.Get;

        note.Get = owner => Note(read?.Invoke(owner), withSha256);

        typeInfo.Properties[typeInfo.Properties.IndexOf(original)] = note;
    }

    private static void ReplaceWhenKey(Type owner, JsonPropertyInfo property, NotLoggedWhenKeyAttribute byKey)
    {
        var read = property.Get;
        var key = owner.GetProperty(byKey.KeyProperty);

        property.Get = o => byKey.Keys.Contains(key?.GetValue(o) as string, StringComparer.OrdinalIgnoreCase) ? Note(read?.Invoke(o), withSha256: true) : read?.Invoke(o);
    }
}
