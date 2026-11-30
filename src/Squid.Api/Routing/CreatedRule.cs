using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Squid.Message.Response;

namespace Squid.Api.Routing;

/// <summary>
/// The one create rule of canonical routes. A route declared with <see cref="CanonicalRouteAttribute.CreatedAt"/> answers a successful create
/// with 201 in the envelope's code (and so in the HTTP status) and a <c>Location</c> naming the created resource's canonical GET. Each route
/// parameter of that GET is read from the response data by name: a property of the data itself, or of the one object the data wraps
/// (<c>{ "environment": { "id": 7 } }</c>). The convention checks at startup that every parameter resolves on the declared response type.
/// </summary>
public static class CreatedRule
{
    public const string LocationHeader = "Location";

    public static void Apply(SquidResponse envelope)
    {
        if (EnvelopeData.IsSuccess(envelope)) envelope.Code = HttpStatusCode.Created;
    }

    public static string Location(string template, object data) => LegacyRouteHeaders.SuccessorPath(template, RouteValuesOf(template, data));

    /// <summary>The properties leading from the response data to the value of <paramref name="parameter"/>; null when it does not resolve.</summary>
    public static IReadOnlyList<PropertyInfo> PathTo(Type dataType, string parameter)
    {
        var direct = PropertyNamed(dataType, parameter);

        if (direct != null) return [direct];

        var wrapped = WrappedObjects(dataType).Select(p => (Wrapper: p, Value: PropertyNamed(p.PropertyType, parameter))).Where(p => p.Value != null).ToList();

        return wrapped.Count == 1 ? [wrapped[0].Wrapper, wrapped[0].Value] : null;
    }

    private static RouteValueDictionary RouteValuesOf(string template, object data) => new(RoutePatternFactory.Parse(template).Parameters.ToDictionary(p => p.Name, p => ValueOf(data, p.Name)));

    private static object ValueOf(object data, string parameter) => PathTo(data.GetType(), parameter)?.Aggregate(data, (value, property) => value == null ? null : property.GetValue(value));

    private static PropertyInfo PropertyNamed(Type type, string name) => type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);

    private static IEnumerable<PropertyInfo> WrappedObjects(Type type) => type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.PropertyType.IsClass && p.PropertyType != typeof(string));
}
