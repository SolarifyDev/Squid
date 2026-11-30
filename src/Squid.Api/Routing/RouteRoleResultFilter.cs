using Microsoft.AspNetCore.Mvc.Filters;

namespace Squid.Api.Routing;

/// <summary>
/// Runs for every result, including the ones the exception filter produces: on a canonical route it sets the HTTP status the envelope
/// carries (<see cref="ResponseStatusDecision"/>); on a legacy route that has a canonical successor it leaves the response exactly as it was and adds the deprecation
/// headers (<see cref="LegacyRouteHeaders"/>). Routes of controllers not yet canonical are not touched.
/// </summary>
public sealed class RouteRoleResultFilter : IAlwaysRunResultFilter
{
    public void OnResultExecuting(ResultExecutingContext context)
    {
        var metadata = context.HttpContext.GetEndpoint()?.Metadata;

        if (metadata?.GetMetadata<CanonicalRouteMetadata>() != null) ApplyEnvelopeStatus(context.Result);

        if (metadata?.GetMetadata<LegacyRouteMetadata>() is { } legacy) AddDeprecationHeaders(context, legacy);
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
    }

    private static void ApplyEnvelopeStatus(IActionResult result)
    {
        if (result is not ObjectResult objectResult) return;

        objectResult.StatusCode = ResponseStatusDecision.Decide(true, objectResult.StatusCode ?? StatusCodes.Status200OK, objectResult.Value);
    }

    private static void AddDeprecationHeaders(ResultExecutingContext context, LegacyRouteMetadata legacy)
    {
        var headers = context.HttpContext.Response.Headers;

        headers[LegacyRouteHeaders.Deprecation] = LegacyRouteHeaders.DeprecationValue(legacy);
        headers[LegacyRouteHeaders.Link] = LegacyRouteHeaders.LinkValue(legacy, context.HttpContext.Request.PathBase, context.RouteData.Values);
    }
}
