namespace Squid.Api.Routing;

/// <summary>
/// Marks a controller whose routes are canonical REST routes: every route declared with <c>[HttpGet]</c>/<c>[HttpPost]</c>/<c>[HttpPut]</c>/
/// <c>[HttpDelete]</c> answers with the envelope's status code and binds route values over the body and query string, while each
/// <see cref="LegacyRouteAttribute"/> keeps an old route answering as before. <see cref="DeprecatedSince"/> (<c>yyyy-MM-dd</c>, UTC) is the
/// date the controller's legacy routes were deprecated, sent in their <c>Deprecation</c> header.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class CanonicalRoutesAttribute(string deprecatedSince) : Attribute
{
    public string DeprecatedSince { get; } = deprecatedSince;
}
