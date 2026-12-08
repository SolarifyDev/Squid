using ModelContextProtocol.Protocol;
using Squid.Api.Mcp.Exceptions;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Message.Commands.Plans;
using Squid.Message.Models.Plans;

namespace Squid.Api.Mcp;

/// <summary>
/// How the apply of a plan that needs a person's confirmation is confirmed through MCP. Never automatically: the server only applies such a plan
/// when the call names the plan as confirmed, and only the server says how. For a client the server cannot ask, a <c>confirmedPlanId</c> the agent
/// sends is a resend (it showed the summary and the person said yes). When the request declares MRTR and form elicitation, the server always asks
/// the client itself (a <c>confirmedPlanId</c> from the model is ignored there), with a request state
/// sealed to this caller, this token and the token's expiry; the answer counts only once that state checks out, as an elicitation.
/// </summary>
public sealed partial class McpToolInvoker
{
    // A plan is asked about at most once per call: an answer that came back is never asked again.
    private bool CanAskToConfirm => _ctx is { Request: { CanElicit: true, RequestState: null } } && _ctx.Bound?.Message is ApplyPlanCommand;

    // Whatever the arguments claim about how the plan was confirmed is dropped. A client the server can ask is always asked: a confirmedPlanId the
    // model sends there is ignored (the person may have said no to the server's own question), so only an answer to that question confirms.
    // A resend confirms only for a client the server cannot ask. A blank confirmedPlanId is none.
    private void ConfirmPlan()
    {
        if (_ctx.Bound.Message is not ApplyPlanCommand apply) return;

        apply.ConfirmationMethod = null;

        if (_ctx.Request.CanElicit || string.IsNullOrWhiteSpace(apply.ConfirmedPlanId)) apply.ConfirmedPlanId = null;

        if (_ctx.Request.RequestState != null) ConfirmByAnswer(apply);
        else if (apply.ConfirmedPlanId != null) apply.ConfirmationMethod = McpConfirmation.Resend;
    }

    private void ConfirmByAnswer(ApplyPlanCommand apply)
    {
        var state = states.Open(_ctx.Request.RequestState, Caller(), apply.Token, DateTimeOffset.UtcNow);
        var refusal = McpConfirmation.RefusalOf(_ctx.Request.InputResponses);

        if (refusal != null)
            throw new PlanNotConfirmedException(state.PlanId, refusal);

        apply.ConfirmedPlanId = state.PlanId;
        apply.ConfirmationMethod = McpConfirmation.Elicitation;
    }

    private InputRequiredException AskToConfirm(PlanConfirmationDto confirmation)
    {
        var apply = (ApplyPlanCommand)_ctx.Bound.Message;
        var caller = Caller();
        var state = states.Seal(new McpRequestStatePayload { PlanId = confirmation.PlanId, UserId = caller.UserId, ApiKeyId = caller.ApiKeyId, TokenHash = McpRequestStateCodec.TokenHash(apply.Token), ExpiresAt = confirmation.ExpiresAt.ToUnixTimeSeconds() });

        Log.Information("MCP tool {Tool} asks the client to have a person confirm plan {PlanId}", _ctx.Tool.Definition.Name, confirmation.PlanId);

        return new InputRequiredException(new Dictionary<string, InputRequest> { [McpConfirmation.InputKey] = InputRequest.ForElicitation(McpConfirmation.Question(confirmation)) }, state);
    }

    private McpRequestStateCaller Caller() => new(currentUser.Id ?? throw new McpRequestStateInvalidException(), provenance.Current.ApiKeyId);

    private CallToolResult ToNotApplied(PlanNotConfirmedException exception)
    {
        Log.Information("MCP tool {Tool}: plan {PlanId} was not confirmed ({Reason}); nothing ran", _ctx.Tool.Definition.Name, exception.PlanId, exception.Reason);

        return McpToolResults.NotApplied(exception);
    }
}
