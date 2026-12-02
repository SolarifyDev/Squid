using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;

namespace Squid.Api.Routing;

/// <summary>
/// Applies <see cref="RouteValueBinder"/> to every bound message of a canonical route, after model binding and before the action runs; a body
/// message the request did not send (canonical copies allow an empty body) is created empty first. Legacy routes are left alone.
/// </summary>
public sealed class RouteValueMergeFilter : IActionFilter, IOrderedFilter
{
    public int Order => -3000;

    public void OnActionExecuting(ActionExecutingContext context)
    {
        if (context.HttpContext.GetEndpoint() is not RouteEndpoint endpoint || endpoint.Metadata.GetMetadata<CanonicalRouteMetadata>() == null) return;

        var routeValues = TemplateRouteValues(endpoint, context.RouteData.Values);

        CreateEmptyBodies(context);

        foreach (var message in context.ActionArguments.Values.Where(v => v != null && RouteValueBinder.IsMessage(v.GetType()))) RouteValueBinder.Merge(message, routeValues);
    }

    public void OnActionExecuted(ActionExecutedContext context)
    {
    }

    // A canonical route accepts a request without a body (its inputs may all come from the route): the bound message starts empty.
    private static void CreateEmptyBodies(ActionExecutingContext context)
    {
        var bodies = context.ActionDescriptor.Parameters.Where(p => p.BindingInfo?.BindingSource == BindingSource.Body && RouteValueBinder.IsMessage(p.ParameterType) && p.ParameterType.GetConstructor(Type.EmptyTypes) != null);

        foreach (var body in bodies.Where(b => !context.ActionArguments.TryGetValue(b.Name, out var value) || value == null)) context.ActionArguments[body.Name] = Activator.CreateInstance(body.ParameterType);
    }

    private static Dictionary<string, string> TemplateRouteValues(RouteEndpoint endpoint, RouteValueDictionary values) => endpoint.RoutePattern.Parameters.Where(p => values.TryGetValue(p.Name, out var value) && value != null).ToDictionary(p => p.Name, p => Convert.ToString(values[p.Name], System.Globalization.CultureInfo.InvariantCulture), StringComparer.OrdinalIgnoreCase);
}
