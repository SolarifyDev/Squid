using System.Net;
using Squid.Core.Services.Common.Exceptions;
using Squid.Message.Contracts;
using Squid.Message.Response;

namespace Squid.Api.Routing;

/// <summary>
/// The one not-found rule of canonical routes. A handler reports that the resource a request addresses is missing in one of three ways, and a
/// canonical route answers each with 404 in the envelope's code (and so in the HTTP status): it throws an exception marked
/// <see cref="IResourceNotFoundException"/>; for a single-resource route served by a bulk command, it succeeds but lists requested ids it
/// could not act on (<see cref="IReportsFailedIds"/>); or, on a GET declared <see cref="CanonicalRouteAttribute.NotFoundWhenNull"/>, it
/// succeeds without data. Legacy routes keep exactly what they answered: the exception filter's own mapping and the envelope as it was.
/// </summary>
public static class NotFoundRule
{
    public static HttpStatusCode ForException(HttpContext httpContext, Exception exception, HttpStatusCode mapped) => CanonicalRouteMetadata.IsCanonical(httpContext) && exception is IResourceNotFoundException ? HttpStatusCode.NotFound : mapped;

    public static void Apply(SquidResponse envelope, CanonicalRouteMetadata canonical)
    {
        if (!EnvelopeData.IsSuccess(envelope)) return;

        var data = EnvelopeData.Of(envelope);

        if (data is IReportsFailedIds { FailIds.Count: > 0 } failed) MarkNotFound(envelope, $"Not found: {string.Join(", ", failed.FailIds)}");

        if (data == null && canonical.NotFoundWhenNull) MarkNotFound(envelope, "Not found");
    }

    private static void MarkNotFound(SquidResponse envelope, string message)
    {
        envelope.Code = HttpStatusCode.NotFound;
        envelope.Msg = message;
    }
}
