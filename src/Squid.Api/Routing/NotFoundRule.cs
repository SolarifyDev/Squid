using System.Net;
using Squid.Core.Services.Common.Exceptions;
using Squid.Message.Contracts;
using Squid.Message.Response;

namespace Squid.Api.Routing;

/// <summary>
/// The one not-found rule of canonical routes. A handler reports that the resource a request addresses is missing in one of two ways, and a
/// canonical route answers both with 404 in the envelope's code (and so in the HTTP status): it throws an exception marked
/// <see cref="IResourceNotFoundException"/>, or, for a single-resource route served by a bulk command, it succeeds but lists requested ids it
/// could not act on (<see cref="IReportsFailedIds"/>). Legacy routes keep exactly what they answered: the exception filter's own mapping and
/// the bulk envelope as it was.
/// </summary>
public static class NotFoundRule
{
    public static HttpStatusCode ForException(HttpContext httpContext, Exception exception, HttpStatusCode mapped) => IsCanonical(httpContext) && exception is IResourceNotFoundException ? HttpStatusCode.NotFound : mapped;

    public static void Apply(SquidResponse envelope)
    {
        if (!EnvelopeData.IsSuccess(envelope) || EnvelopeData.Of(envelope) is not IReportsFailedIds { FailIds.Count: > 0 } failed) return;

        envelope.Code = HttpStatusCode.NotFound;
        envelope.Msg = $"Not found: {string.Join(", ", failed.FailIds)}";
    }

    private static bool IsCanonical(HttpContext httpContext) => httpContext.GetEndpoint()?.Metadata.GetMetadata<CanonicalRouteMetadata>() != null;
}
