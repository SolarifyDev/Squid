namespace Squid.Api.Routing;

/// <summary>
/// Keeps a route clients already call working on an action of a <see cref="CanonicalRoutesAttribute"/> controller. The route answers exactly
/// as it always has (verb, binding, HTTP 200 with the status in the envelope) and advertises its successor: the action's own canonical route,
/// or, when the legacy route has a different request or response shape, the canonical route of the action named by <see cref="Successor"/>.
/// The template is relative to the controller route unless it starts with <c>/</c> or <c>~/</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class LegacyRouteAttribute(string httpMethod, string template) : Attribute
{
    public string HttpMethod { get; } = httpMethod;

    public string Template { get; } = template;

    /// <summary>The method name of the action whose canonical route succeeds this one; empty means this action's own canonical route.</summary>
    public string Successor { get; init; }
}
