using System.Net;
using Squid.Core.Middlewares.SpaceScope;

namespace Squid.Api.Routing;

/// <summary>
/// What a canonical route or MCP answers a caller who is no member of the space the request names: 403, like any other refusal, and the same whether that space exists or not. Legacy routes keep the
/// exception filter's own mapping.
/// </summary>
public static class SpaceRefusalRule
{
    public static HttpStatusCode ForException(HttpContext httpContext, Exception exception, HttpStatusCode mapped) => CanonicalRouteMetadata.IsCanonical(httpContext) ? ForCanonical(exception, mapped) : mapped;

    public static HttpStatusCode ForCanonical(Exception exception, HttpStatusCode mapped) => exception is CrossSpaceAccessDeniedException ? HttpStatusCode.Forbidden : mapped;
}
