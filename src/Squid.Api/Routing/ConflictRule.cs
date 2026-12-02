using System.Net;
using Squid.Core.Services.Common.Exceptions;

namespace Squid.Api.Routing;

/// <summary>
/// The one conflict rule of canonical routes: an exception marked <see cref="IResourceConflictException"/> answers 409 in the envelope's code
/// (and so in the HTTP status). Legacy routes keep the exception filter's own mapping.
/// </summary>
public static class ConflictRule
{
    public static HttpStatusCode ForException(HttpContext httpContext, Exception exception, HttpStatusCode mapped) => CanonicalRouteMetadata.IsCanonical(httpContext) && exception is IResourceConflictException ? HttpStatusCode.Conflict : mapped;
}
