using System.Collections;
using System.Text.Json.Serialization.Metadata;
using Squid.Message.Attributes;

namespace Squid.Core.Middlewares.Logging;

/// <summary>
/// A resolver modifier for what is written to the log: each <see cref="NotLoggedAttribute"/> property is written as a short note of its size instead of its value
/// (<c>[not logged, 1234 characters]</c>, <c>[not logged, 3 items]</c>), and left out when it is null. It follows the declared types down through nested objects and collections.
/// </summary>
public static class NotLoggedJson
{
    public static void ReplaceWithSize(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object) return;

        foreach (var property in typeInfo.Properties.Where(IsNotLogged).ToList()) Replace(typeInfo, property);
    }

    public static string Note(object value) => value switch
    {
        null => null,
        string text => $"[not logged, {text.Length} characters]",
        ICollection collection => $"[not logged, {collection.Count} items]",
        _ => "[not logged]"
    };

    private static bool IsNotLogged(JsonPropertyInfo property) => property.AttributeProvider?.IsDefined(typeof(NotLoggedAttribute), true) == true;

    // The note is text whatever the property's own type is, so the property is swapped for a string one of the same name, in the same place.
    private static void Replace(JsonTypeInfo typeInfo, JsonPropertyInfo original)
    {
        var note = typeInfo.CreateJsonPropertyInfo(typeof(string), original.Name);
        var read = original.Get;

        note.Get = owner => Note(read?.Invoke(owner));

        typeInfo.Properties[typeInfo.Properties.IndexOf(original)] = note;
    }
}
