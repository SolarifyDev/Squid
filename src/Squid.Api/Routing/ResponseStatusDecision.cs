using Squid.Message.Response;

namespace Squid.Api.Routing;

/// <summary>
/// Decides the HTTP status of a response. A legacy route keeps the status the action or the exception filter chose (HTTP 200 for every
/// handled error, the real status living only in the envelope). A canonical route answers with the envelope's <c>Code</c>, for successes
/// and failures alike, so no controller chooses a status; an envelope without a code is a success (200). Anything that is not an envelope
/// keeps its status.
/// </summary>
public static class ResponseStatusDecision
{
    public static int Decide(bool canonical, int currentStatus, object value)
    {
        if (!canonical || value is not SquidResponse envelope) return currentStatus;

        return envelope.Code == default ? StatusCodes.Status200OK : (int)envelope.Code;
    }
}
