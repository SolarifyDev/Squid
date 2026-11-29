using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using Squid.Message.Attributes;

namespace Squid.Api.Routing;

/// <summary>
/// The one binding rule of canonical routes: a route value replaces the same-named property (or the property naming it with
/// <see cref="FromRouteValueAttribute"/>) of a bound message, whatever the body or query string gave it. The URL is the authority on which
/// resource a request is about, so a conflicting body or query value can never redirect it. A value assigned to a collection property
/// becomes a one-element collection.
/// </summary>
public static class RouteValueBinder
{
    public static void Merge(object target, IReadOnlyDictionary<string, string> routeValues)
    {
        foreach (var (name, value) in routeValues)
        {
            var property = FindProperty(target.GetType(), name);

            if (property == null) continue;

            property.SetValue(target, Convert(value, property.PropertyType));
        }
    }

    public static PropertyInfo FindProperty(Type type, string routeValueName)
    {
        if (!IsMessage(type)) return null;

        var writable = type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite && p.SetMethod!.IsPublic).ToList();

        return writable.FirstOrDefault(p => string.Equals(p.GetCustomAttribute<FromRouteValueAttribute>()?.Name, routeValueName, StringComparison.OrdinalIgnoreCase))
            ?? writable.FirstOrDefault(p => p.GetCustomAttribute<FromRouteValueAttribute>() == null && string.Equals(p.Name, routeValueName, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsMessage(Type type) => type.IsClass && type != typeof(string);

    private static object Convert(string value, Type propertyType)
    {
        var elementType = CollectionElementType(propertyType);

        if (elementType == null) return ConvertScalar(value, propertyType);

        var list = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(elementType))!;
        list.Add(ConvertScalar(value, elementType));

        return propertyType.IsArray ? ToArray(list, elementType) : list;
    }

    private static object ConvertScalar(string value, Type type) => TypeDescriptor.GetConverter(type).ConvertFromString(null, CultureInfo.InvariantCulture, value);

    private static Type CollectionElementType(Type type)
    {
        if (type == typeof(string)) return null;

        if (type.IsArray) return type.GetElementType();

        var enumerable = type.IsGenericType ? type.GetGenericArguments() : [];

        return enumerable.Length == 1 && type.IsAssignableFrom(typeof(List<>).MakeGenericType(enumerable[0])) ? enumerable[0] : null;
    }

    private static Array ToArray(System.Collections.IList list, Type elementType)
    {
        var array = Array.CreateInstance(elementType, list.Count);

        list.CopyTo(array, 0);

        return array;
    }
}
