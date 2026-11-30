using System.Reflection;
using System.Text.Json;
using Squid.Message.Attributes;

namespace Squid.Core.Services.Deployments.Account;

/// <summary>
/// Removes the whitespace a paste leaves around a <see cref="TrimmedFieldAttribute"/> credential field (spaces, tabs, line
/// breaks, non-breaking and zero-width spaces, a byte-order mark). Applied whenever credentials are read
/// (<see cref="DeploymentAccountCredentialsConverter"/>) and when an edit sets a field, so new and edited accounts are
/// stored without it and accounts already stored with it work wherever they are used. Such a value is never valid with
/// whitespace around it, so trimming can only turn a value that always failed into one that works.
/// </summary>
public static class CredentialFieldTrimming
{
    public static T Apply<T>(T credentials)
    {
        if (credentials == null) return credentials;

        foreach (var field in TrimmedFields(credentials.GetType()))
            field.SetValue(credentials, Trim((string)field.GetValue(credentials)));

        return credentials;
    }

    /// <summary>The value an edit sets on <paramref name="field"/>: trimmed when the field is a trimmed one.</summary>
    public static string Normalize(PropertyInfo field, string value) => field.IsDefined(typeof(TrimmedFieldAttribute)) ? Trim(value) : value;

    /// <summary>The trimmed fields of <paramref name="credentialsType"/> that <paramref name="json"/> sends with whitespace around them.</summary>
    public static IReadOnlyList<string> FieldsWithSurroundingWhitespace(Type credentialsType, JsonElement? json)
    {
        if (credentialsType == null || json is not { ValueKind: JsonValueKind.Object } sent) return Array.Empty<string>();

        return TrimmedFields(credentialsType).Where(field => HasSurroundingWhitespace(ReadString(sent, field.Name))).Select(field => field.Name).ToList();
    }

    public static string Trim(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;

        var (start, end) = (0, value.Length);

        while (start < end && IsInvisible(value[start])) start++;
        while (end > start && IsInvisible(value[end - 1])) end--;

        return value[start..end];
    }

    private static bool HasSurroundingWhitespace(string value) => value != null && Trim(value) != value;

    private static bool IsInvisible(char c) => char.IsWhiteSpace(c) || c is '\u200B' or '\uFEFF';

    private static string ReadString(JsonElement json, string name) => json.EnumerateObject().Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String).Select(p => p.Value.GetString()).FirstOrDefault();

    private static IEnumerable<PropertyInfo> TrimmedFields(Type type) => type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.PropertyType == typeof(string) && p.CanWrite && p.IsDefined(typeof(TrimmedFieldAttribute)));
}
