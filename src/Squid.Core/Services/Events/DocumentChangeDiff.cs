using System.Collections;
using System.Reflection;
using System.Text.Json;
using Squid.Message.Attributes;
using Squid.Message.Models.Events;

namespace Squid.Core.Services.Events;

/// <summary>
/// Compares two versions of a settings object field by field and lists what changed, for the audit history. Nested
/// objects are walked (<c>Proxy.Host</c>), lists compare as a whole, and a property marked <see cref="SecretFieldAttribute"/>
/// is reported as changed without either value.
/// </summary>
public static class DocumentChangeDiff
{
    public static List<DocumentFieldChange> Compare(object before, object after, string prefix)
    {
        var type = (after ?? before)?.GetType();

        if (type == null) return new();

        var changes = new List<DocumentFieldChange>();

        foreach (var property in ReadableProperties(type))
            AddPropertyChanges(changes, property, before, after, Join(prefix, property.Name));

        return changes;
    }

    public static DocumentFieldChange Value(string field, string oldValue, string newValue) => string.Equals(oldValue, newValue, StringComparison.Ordinal) ? null : new DocumentFieldChange { Field = field, OldValue = oldValue, NewValue = newValue };

    public static DocumentFieldChange Secret(string field, string oldValue, string newValue) => string.Equals(oldValue, newValue, StringComparison.Ordinal) ? null : new DocumentFieldChange { Field = field, IsSecret = true };

    private static void AddPropertyChanges(List<DocumentFieldChange> changes, PropertyInfo property, object before, object after, string field)
    {
        var oldValue = before == null ? null : property.GetValue(before);
        var newValue = after == null ? null : property.GetValue(after);

        if (IsNestedObject(property.PropertyType))
        {
            changes.AddRange(Compare(oldValue, newValue, field));
            return;
        }

        var change = property.IsDefined(typeof(SecretFieldAttribute)) ? Secret(field, Render(oldValue), Render(newValue)) : Value(field, Render(oldValue), Render(newValue));

        if (change != null) changes.Add(change);
    }

    private static IEnumerable<PropertyInfo> ReadableProperties(Type type) => type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanRead && p.GetIndexParameters().Length == 0);

    private static bool IsNestedObject(Type type) => type.IsClass && type != typeof(string) && !typeof(IEnumerable).IsAssignableFrom(type);

    private static string Render(object value) => value switch
    {
        null => null,
        string s => s,
        IEnumerable list => JsonSerializer.Serialize(list),
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)
    };

    private static string Join(string prefix, string name) => string.IsNullOrEmpty(prefix) ? name : $"{prefix}.{name}";
}
