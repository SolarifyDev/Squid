using System.Net;
using Squid.Api.Errors;
using Squid.Api.Mcp.Exceptions;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Idempotency.Exceptions;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Services.Plans;
using Squid.Message.Response;

namespace Squid.Api.Mcp;

/// <summary>
/// The one line an AI agent reads after a failed tool call to decide what to do next, from the error envelope (<see cref="SquidErrorResponses"/>):
/// its error kind first, then its status code. Every failure has one.
/// </summary>
public static class McpNextSteps
{
    public const string TellTheUser = "A person must do this in Squid; tell the user, and do not retry.";

    public static string For(SquidResponse envelope, Exception exception) => ForErrorKind(envelope, exception) ?? ForStatus(envelope);

    private static string ForErrorKind(SquidResponse envelope, Exception exception) => envelope.ErrorKind switch
    {
        HumanOnlyOperationException.ErrorKind or NotAvailableToAiAgentsException.ErrorKind or InteractiveSessionRequiredException.ErrorKind => TellTheUser,
        AiAgentAccessDisabledException.ErrorKind => "AI agents are disabled in this space; tell the user, and do not retry.",
        AiAgentWritesDisabledException.ErrorKind => "AI agents may only read in this space; tell the user, and do not retry the change.",
        AiAgentSpaceUnresolvedException.ErrorKind => "Pass spaceId (squid_get_context lists your spaces), then call again.",
        PlanRequiredException.ErrorKind or IdempotencyKeyRequiredException.ErrorKind or OperationChangesStateException.ErrorKind => "This operation changes state, and these tools only read; do not retry it here.",
        IdempotentRequestInFlightException.ErrorKind or PlanApplyInProgressException.ErrorKind => $"Wait {SquidErrorResponses.RetryAfterSeconds(exception) ?? 1}s, then call again with the same arguments.",
        PlanIssueCodes.UnknownOperation => "Find the operation id with squid_search_operations, then call again.",
        PlanIssueCodes.OperationNotPlannable => "This operation cannot be called by an agent; find another with squid_search_operations.",
        PlanIssueCodes.MissingRouteValue or PlanIssueCodes.InvalidBody => "Fix the arguments (squid_describe_operation shows them), then call again.",
        _ => null
    };

    private static string ForStatus(SquidResponse envelope) => envelope.Code switch
    {
        HttpStatusCode.Forbidden when envelope.MissingPermission != null => $"Your key lacks the {envelope.MissingPermission} permission (roles that grant it: {string.Join(", ", envelope.SuggestedRoles ?? [])}); tell the user, and do not retry.",
        HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => "You are not allowed to do this; tell the user, and do not retry.",
        HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => envelope.FieldErrors is { Count: > 0 } errors ? $"Fix {string.Join(", ", errors.Select(e => e.Field))}, then call again." : "Fix the arguments, then call again.",
        HttpStatusCode.NotFound => "Check the id with a list or search tool, then call again.",
        HttpStatusCode.Conflict => "The state changed under you; read it again before you retry.",
        _ => "Squid failed on the server; do not retry blindly, tell the user."
    };
}
