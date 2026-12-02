namespace Squid.Api.Routing;

public static class CanonicalRoutesMvcOptionsExtensions
{
    /// <summary>Registers the whole canonical-route mechanism: the convention that builds the canonical endpoints and links legacy ones to them, the route-value binding rule and the status/deprecation result filter.</summary>
    public static void AddCanonicalRoutes(this MvcOptions options)
    {
        options.Conventions.Add(new CanonicalRouteConvention());
        options.Filters.Add<RouteValueMergeFilter>();
        options.Filters.Add<RouteRoleResultFilter>();
    }
}
