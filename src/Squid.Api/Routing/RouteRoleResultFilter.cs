using Microsoft.AspNetCore.Mvc.Filters;
using Squid.Message.Response;

namespace Squid.Api.Routing;

/// <summary>
/// Runs for every result, including the ones the exception filter produces: on a canonical route it applies the canonical response rules to
/// the envelope (<see cref="NotFoundRule"/>, <see cref="CreatedRule"/>), sets the HTTP status the envelope then carries
/// (<see cref="ResponseStatusDecision"/>) and, for a create, the <c>Location</c>; on a legacy route that has a canonical successor it leaves the
/// response exactly as it was (dropping the warnings only canonical responses carry) and adds the deprecation headers (<see cref="LegacyRouteHeaders"/>). Routes of controllers not yet canonical are not touched.
/// </summary>
public sealed class RouteRoleResultFilter : IAlwaysRunResultFilter
{
    public void OnResultExecuting(ResultExecutingContext context)
    {
        var metadata = context.HttpContext.GetEndpoint()?.Metadata;

        if (metadata?.GetMetadata<CanonicalRouteMetadata>() is { } canonical) ApplyCanonicalRules(context, canonical);

        if (metadata?.GetMetadata<LegacyRouteMetadata>() is { } legacy) KeepLegacyShape(context, legacy);
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
    }

    private static void ApplyCanonicalRules(ResultExecutingContext context, CanonicalRouteMetadata canonical)
    {
        if (context.Result is not ObjectResult result) return;

        if (result.Value is SquidResponse envelope) RefineEnvelope(envelope, canonical);

        result.StatusCode = ResponseStatusDecision.Decide(true, result.StatusCode ?? StatusCodes.Status200OK, result.Value);

        if (result.StatusCode == StatusCodes.Status201Created && canonical.CreatedAtTemplate != null && result.Value is SquidResponse created) AddLocation(context, canonical.CreatedAtTemplate, created);
    }

    private static void RefineEnvelope(SquidResponse envelope, CanonicalRouteMetadata canonical)
    {
        NotFoundRule.Apply(envelope, canonical);

        if (canonical.CreatedAtTemplate != null) CreatedRule.Apply(envelope);
    }

    private static void AddLocation(ResultExecutingContext context, string template, SquidResponse envelope) => context.HttpContext.Response.Headers[CreatedRule.LocationHeader] = context.HttpContext.Request.PathBase + CreatedRule.Location(template, EnvelopeData.Of(envelope));

    private static void KeepLegacyShape(ResultExecutingContext context, LegacyRouteMetadata legacy)
    {
        DropWarnings(context);
        AddDeprecationHeaders(context, legacy);
    }

    // Warnings are a canonical addition: a legacy route answers exactly what it answered before them.
    private static void DropWarnings(ResultExecutingContext context)
    {
        if (context.Result is ObjectResult { Value: IHasWarnings warned }) warned.Warnings = null;
    }

    private static void AddDeprecationHeaders(ResultExecutingContext context, LegacyRouteMetadata legacy)
    {
        var headers = context.HttpContext.Response.Headers;

        headers[LegacyRouteHeaders.Deprecation] = LegacyRouteHeaders.DeprecationValue(legacy);
        headers[LegacyRouteHeaders.Link] = LegacyRouteHeaders.LinkValue(legacy, context.HttpContext.Request.PathBase, context.RouteData.Values);
    }
}
