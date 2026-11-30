namespace Squid.Api.Routing;

/// <summary>
/// Adds a canonical route to an action of a <see cref="CanonicalRoutesAttribute"/> controller: <see cref="HttpMethod"/> on
/// <see cref="Template"/>, relative to the controller's canonical base. The action's existing <c>[Http*]</c> routes are left exactly as they
/// are and become its legacy routes; an action with no <c>[Http*]</c> route is canonical only.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class CanonicalRouteAttribute(string httpMethod, string template) : Attribute
{
    public string HttpMethod { get; } = httpMethod;

    public string Template { get; } = template;
}
