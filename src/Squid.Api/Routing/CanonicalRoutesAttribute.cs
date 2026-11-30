namespace Squid.Api.Routing;

/// <summary>
/// Marks a controller that declares canonical REST routes with <see cref="CanonicalRouteAttribute"/>. Canonical routes live under
/// <see cref="Prefix"/>, at the controller's canonical base: its own route with a leading <c>api</c> segment replaced by the prefix
/// (<c>api/target-tags</c> → <c>api/v2/target-tags</c>, <c>auth</c> → <c>api/v2/auth</c>), or <see cref="Resource"/> under the prefix when set.
/// Every route the controller already declares stays a legacy route, untouched. <see cref="DeprecatedSince"/> (<c>yyyy-MM-dd</c>, UTC) is the
/// date the controller's legacy routes that have a canonical successor were deprecated, sent in their <c>Deprecation</c> header.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class CanonicalRoutesAttribute(string deprecatedSince) : Attribute
{
    public const string Prefix = "api/v2";

    public string DeprecatedSince { get; } = deprecatedSince;

    /// <summary>The canonical base under <see cref="Prefix"/> when it differs from the controller's route, e.g. <c>user-roles</c> for <c>api/userroles</c>.</summary>
    public string Resource { get; init; }
}
