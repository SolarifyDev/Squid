using System.Net;
using Squid.Core.Middlewares.SpaceScope;
using Squid.Core.Services.Common.Exceptions;
using Squid.Message.Response;

namespace Squid.Api.Errors;

/// <summary>
/// The one status rule of canonical operations, the same over REST, MCP and the in-product assistant. An exception marked <see cref="IResourceNotFoundException"/> is 404, one marked
/// <see cref="IResourceConflictException"/> is 409, and a caller who is no member of the space they name gets 403, the same whether that space exists or not. Everything else keeps the mapping of
/// <see cref="SquidErrorResponses"/>, which is all a legacy route answers.
/// </summary>
public static class CanonicalErrorRule
{
    public static SquidResponse From(Exception exception)
    {
        var response = SquidErrorResponses.From(exception);

        response.Code = StatusFor(exception);

        return response;
    }

    public static HttpStatusCode StatusFor(Exception exception) => exception switch
    {
        CrossSpaceAccessDeniedException => HttpStatusCode.Forbidden,
        IResourceConflictException => HttpStatusCode.Conflict,
        IResourceNotFoundException => HttpStatusCode.NotFound,
        _ => SquidErrorResponses.StatusFor(exception)
    };
}
