using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Squid.Message.Response;

namespace Squid.Api.Routing;

/// <summary>
/// The one create rule of canonical routes. A route declared with <see cref="CanonicalRouteAttribute.CreatedAt"/> answers a successful create
/// with 201 in the envelope's code (and so in the HTTP status) and a <c>Location</c> naming the created resource's canonical GET. Each route
/// parameter of that GET is read from the response data by name: a property of the data itself, or of exactly one object it wraps
/// up to <see cref="MaxWrapDepth"/> deep (<c>{ "environment": { "id": 7 } }</c>). The convention checks at startup that every parameter resolves on the declared response type.
/// </summary>
public static class CreatedRule
{
    public const string LocationHeader = "Location";

    public static void Apply(SquidResponse envelope)
    {
        if (EnvelopeData.IsSuccess(envelope)) envelope.Code = HttpStatusCode.Created;
    }

    public static string Location(string template, object data) => LegacyRouteHeaders.SuccessorPath(template, RouteValuesOf(template, data));

    /// <summary>How many objects deep the data may wrap the created resource (<c>{ "lifecyclePhase": { "lifecycle": { "id": 7 } } }</c> is two).</summary>
    public const int MaxWrapDepth = 3;

    /// <summary>
    /// The properties leading from the response data to the value of <paramref name="parameter"/>, searched breadth-first through wrapped
    /// objects up to <see cref="MaxWrapDepth"/>: the shallowest level that has the property must have it exactly once. Null when it does not
    /// resolve or is ambiguous.
    /// </summary>
    public static IReadOnlyList<PropertyInfo> PathTo(Type dataType, string parameter)
    {
        List<PropertyInfo[]> level = [[]];

        for (var depth = 0; depth <= MaxWrapDepth && level.Count > 0; depth++)
        {
            var matches = level.Select(path => path.Append(PropertyNamed(TypeAt(dataType, path), parameter)).ToArray()).Where(path => path[^1] != null).ToList();

            if (matches.Count > 0) return matches.Count == 1 ? matches[0] : null;

            level = level.SelectMany(path => WrappedObjects(TypeAt(dataType, path)).Select(wrapper => path.Append(wrapper).ToArray())).ToList();
        }

        return null;
    }

    private static Type TypeAt(Type dataType, PropertyInfo[] path) => path.Length == 0 ? dataType : path[^1].PropertyType;

    private static RouteValueDictionary RouteValuesOf(string template, object data) => new(RoutePatternFactory.Parse(template).Parameters.ToDictionary(p => p.Name, p => ValueOf(data, p.Name)));

    private static object ValueOf(object data, string parameter) => PathTo(data.GetType(), parameter)?.Aggregate(data, (value, property) => value == null ? null : property.GetValue(value));

    private static PropertyInfo PropertyNamed(Type type, string name) => type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);

    private static IEnumerable<PropertyInfo> WrappedObjects(Type type) => type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.PropertyType.IsClass && p.PropertyType != typeof(string) && !typeof(System.Collections.IEnumerable).IsAssignableFrom(p.PropertyType));
}
