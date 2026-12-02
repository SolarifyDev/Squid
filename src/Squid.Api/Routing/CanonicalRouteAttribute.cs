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

    /// <summary>
    /// For a route that creates a resource: the name of the action method in the same controller whose canonical GET reads the created
    /// resource. A successful create then answers 201 with a <c>Location</c> to that GET (<see cref="CreatedRule"/>).
    /// </summary>
    public string CreatedAt { get; init; }

    /// <summary>
    /// For a GET that reads one resource and whose handler answers a missing resource with no data: such an answer is a 404
    /// (<see cref="NotFoundRule"/>). Declared, never implied, since a read may answer no data for "not ready yet".
    /// </summary>
    public bool NotFoundWhenNull { get; init; }
}
