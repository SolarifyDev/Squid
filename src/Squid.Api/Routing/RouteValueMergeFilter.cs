using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;

namespace Squid.Api.Routing;

/// <summary>Applies <see cref="RouteValueBinder"/> to every bound message of a canonical route, after model binding and before the action runs. Legacy routes are left alone.</summary>
public sealed class RouteValueMergeFilter : IActionFilter, IOrderedFilter
{
    public int Order => -3000;

    public void OnActionExecuting(ActionExecutingContext context)
    {
        if (context.HttpContext.GetEndpoint() is not RouteEndpoint endpoint || endpoint.Metadata.GetMetadata<CanonicalRouteMetadata>() == null) return;

        var routeValues = TemplateRouteValues(endpoint, context.RouteData.Values);

        foreach (var message in context.ActionArguments.Values.Where(v => v != null && RouteValueBinder.IsMessage(v.GetType()))) RouteValueBinder.Merge(message, routeValues);
    }

    public void OnActionExecuted(ActionExecutedContext context)
    {
    }

    private static Dictionary<string, string> TemplateRouteValues(RouteEndpoint endpoint, RouteValueDictionary values) => endpoint.RoutePattern.Parameters.Where(p => values.TryGetValue(p.Name, out var value) && value != null).ToDictionary(p => p.Name, p => Convert.ToString(values[p.Name], System.Globalization.CultureInfo.InvariantCulture), StringComparer.OrdinalIgnoreCase);
}
