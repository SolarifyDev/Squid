using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Squid.Api.Routing;

namespace Squid.Api.OpenApi;

/// <summary>
/// The one place operation ids are decided. A canonical operation keeps the id its route was built with (<see cref="CanonicalRouteMetadata"/>,
/// <c>{Controller}_{Action}</c>); a legacy operation is <c>{Controller}_{Action}_Legacy</c>, numbered only when the action has several legacy
/// routes, by the ordinal order of those routes so the id never depends on discovery order. The suffix keeps legacy ids apart from canonical ones
/// and keeps them stable when the controller later gains canonical routes.
/// </summary>
public static class OpenApiOperationIds
{
    public const string LegacySuffix = "_Legacy";

    public static string Of(ApiDescription description, IEnumerable<ApiDescription> all)
    {
        if (description.Metadata<CanonicalRouteMetadata>() is { } canonical) return canonical.OperationId;

        var routes = all.Where(d => !d.IsCanonical() && d.IsSameAction(description)).Select(d => d.RouteKey()).ToList();

        return Legacy(description.Action().ControllerName, description.Action().ActionName, description.RouteKey(), routes);
    }

    public static string Legacy(string controller, string action, string route, IReadOnlyCollection<string> actionRoutes)
    {
        var ordered = actionRoutes.Append(route).Distinct(StringComparer.Ordinal).OrderBy(r => r, StringComparer.Ordinal).ToList();
        var stem = $"{controller}_{action}{LegacySuffix}";

        return ordered.Count == 1 ? stem : $"{stem}{ordered.IndexOf(route) + 1}";
    }
}
