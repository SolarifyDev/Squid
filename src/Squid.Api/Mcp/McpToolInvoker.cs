using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Squid.Api.Errors;
using Squid.Api.Mcp.Exceptions;
using Squid.Api.OpenApi;
using Squid.Api.Routing;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Idempotency.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Messaging;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Services.Secrets;
using Squid.Core.Settings.Mcp;
using Squid.Core.Settings.Secrets;
using Squid.Message.Commands.Plans;
using Squid.Message.Contracts;
using Squid.Message.Models.AiAgents;
using Squid.Message.Models.Plans;
using Squid.Message.Requests.Plans;
using Squid.Message.Response;

namespace Squid.Api.Mcp;

/// <summary>
/// <see cref="IMcpToolInvoker"/> over the request's own scope: the operation binder (the one binding rule of canonical routes), the agent call
/// context and the Mediator. Each call is one flat pipeline: EnsureNoPlainSecrets → BindArguments → BuildMessage → EnsureKind → AssignSpace →
/// ResumeAskedSecretsAsync → ConfirmPlan → Submit → Dispatch → AskForSecrets → ToToolResult (McpToolInvoker.Secrets.cs says how secrets are asked
/// for). The message is declared submitted, so the AI-agent gate checks it as a top-level call, and it runs through the same pipe as REST
/// (authorization, space scope, validation, the gate, idempotency). A read carries no credentials; the apply of a plan and a tool's direct (Low)
/// change carry an idempotency key (McpToolInvoker.Confirmation.cs says how its confirmation is handled). A plan's operations are read exactly as
/// sent, so a reference to an earlier operation's result stays a reference. Any failure becomes an <c>isError</c> result; a malformed call is a
/// protocol error and is left to the SDK, and so is a question for the person (MRTR).
/// </summary>
public sealed partial class McpToolInvoker(IMediator mediator, IAgentCallContext callContext, IOperationBinder binder, McpToolCatalog catalog, McpSetting setting, MediatorMessageCatalog messages, McpRequestStateCodec states, ICurrentUser currentUser, IRequestProvenanceAccessor provenance, McpSecretStateCodec secretStates, ISecretSlotService slots, SecretSlotSetting slotSetting, IHttpContextAccessor httpContext, TimeProvider time = null) : IMcpToolInvoker
{
    private static readonly JsonSerializerOptions PlanBodyOptions = new(JsonSerializerDefaults.Web);

    private McpToolCall _ctx;

    public async Task<CallToolResult> InvokeAsync(McpTool tool, McpToolRequest request, CancellationToken ct)
    {
        try
        {
            _ctx = new McpToolCall(tool, request);

            EnsureNoPlainSecrets();
            BindArguments();
            BuildMessage();
            EnsureKind();
            AssignSpace();
            await ResumeAskedSecretsAsync(ct).ConfigureAwait(false);
            ConfirmPlan();
            Submit();
            await DispatchAsync(ct).ConfigureAwait(false);
            AskForSecrets();

            return ToToolResult();
        }
        catch (PlanConfirmationRequiredException ex) when (CanAskToConfirm)
        {
            throw AskToConfirm(ex.Confirmation);
        }
        catch (PlanNotConfirmedException ex)
        {
            return ToNotApplied(ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not McpProtocolException and not InputRequiredException)
        {
            return ToErrorResult(ex);
        }
    }

    private void BindArguments() => _ctx.Arguments = McpArguments.Bind(_ctx.Tool, _ctx.Request.Arguments, setting, catalog.MessageTypeOf);

    private void BuildMessage() => _ctx.Bound = _ctx.Tool.Definition.CarriesPlan ? ReadPlanMessage() : binder.Bind(_ctx.Arguments.Operation);

    // As REST reads the body of a plan route: the binder would turn a reference in the plan's operations into a placeholder.
    private BoundOperation ReadPlanMessage()
    {
        var type = _ctx.Tool.Operation.MessageType;

        try
        {
            var message = _ctx.Arguments.Operation.Body?.Deserialize(type, PlanBodyOptions) ?? Activator.CreateInstance(type);

            return new BoundOperation(message, _ctx.Tool.Operation.HttpMethod, messages.ResponseOf(type), [], []);
        }
        catch (JsonException ex)
        {
            throw new PlanOperationRejectedException(PlanIssueCodes.InvalidBody, $"The arguments do not match {type.Name}: {ex.Message}");
        }
    }

    // A tool sends only the kind of call it is declared for: squid_call_read never sends a change, whatever operation it is named.
    private void EnsureKind()
    {
        if (AgentRiskPolicy.KindWhenSent(_ctx.Bound.Message.GetType()) != _ctx.Tool.Definition.Kind)
            throw new OperationChangesStateException(_ctx.Tool.Definition.Name, _ctx.Arguments.Operation.OperationId);
    }

    // The spaceId argument is the message's SpaceId, exactly as a REST body's spaceId: membership and same-space checks run on it in the pipe.
    private void AssignSpace()
    {
        if (_ctx.Arguments.SpaceId is not { } spaceId || _ctx.Bound.Message is not ISpaceScoped) return;

        MessageSpaces.Assign(_ctx.Bound.Message, spaceId);
    }

    private void Submit() => callContext.Submit(_ctx.Bound.Message, CredentialsOf());

    // An apply always carries an idempotency key, the call's own or one derived from its token, and a direct change the call's own or one derived
    // from its arguments, so a model that retries either replays it instead of running it twice. A read carries none.
    private AgentCallCredentials CredentialsOf() => _ctx.Bound.Message switch
    {
        ApplyPlanCommand apply => new AgentCallCredentials(_ctx.Arguments.IdempotencyKey ?? McpIdempotencyKeys.DefaultFor(apply.Token)),
        _ when _ctx.Tool.Definition.SendsChange => new AgentCallCredentials(_ctx.Arguments.IdempotencyKey ?? McpIdempotencyKeys.ForCall(_ctx.Tool.Definition.Name, ArgumentsJson(), (time ?? TimeProvider.System).GetUtcNow(), _ctx.Tool.Definition.AnswerLifetime)),
        _ => null
    };

    private string ArgumentsJson() => CanonicalJson.Of(JsonSerializer.SerializeToNode(new { _ctx.Arguments.Operation.RouteValues, _ctx.Arguments.Operation.Body, _ctx.Arguments.SpaceId }));

    private async Task DispatchAsync(CancellationToken ct)
    {
        try
        {
            _ctx.Response = (SquidResponse)await MediatorDispatch.SendAsync(mediator, _ctx.Bound.Message, _ctx.Bound.ResponseType, ct).ConfigureAwait(false);
        }
        finally
        {
            callContext.Exit(_ctx.Bound.Message);
        }
    }

    private CallToolResult ToToolResult() => _ctx.Bound.Message switch
    {
        CreatePlanRequest preview => McpToolResults.Preview(_ctx.Response, preview, setting.MaxResultChars),
        ApplyPlanCommand => McpToolResults.Applied(_ctx.Response, setting.MaxResultChars),
        _ => McpToolResults.Read(_ctx.Response, setting.MaxResultChars)
    };

    private CallToolResult ToErrorResult(Exception exception)
    {
        LogFailure(exception);

        return McpToolResults.Error(exception, NextStepOverride(exception));
    }

    // Two answers the generic next step would get wrong: a retry whose stored result stands, and, for the in-product assistant, a confirmation it can only wait for (its own confirmedPlanId counts for nothing).
    private string NextStepOverride(Exception exception)
    {
        if (IsRetryOfAnAnsweredApply(exception)) return McpNextSteps.AlreadyApplied;

        return exception is PlanConfirmationRequiredException && provenance.Current.Origin == Squid.Message.Enums.AiAgents.CallerOrigin.Assistant ? McpNextSteps.AwaitPersonsApproval : null;
    }

    // The key derived from the token names one plan, so a reuse under it is a retry of that plan's apply that no longer matches what was stored:
    // one confirmed through the server's question stored the server-set confirmation, which a plain retry does not carry. Its stored result stands.
    private bool IsRetryOfAnAnsweredApply(Exception exception) => exception is IdempotencyKeyReusedException && _ctx?.Bound?.Message is ApplyPlanCommand && _ctx.Arguments.IdempotencyKey == null;

    // A server failure is an error, as on REST; a refusal the agent can act on (403, 404, validation) is a warning.
    private void LogFailure(Exception exception)
    {
        var tool = _ctx?.Tool.Definition.Name;

        if ((int)SpaceRefusalRule.ForCanonical(exception, SquidErrorResponses.StatusFor(exception)) >= 500) Log.Error(exception, "MCP tool {Tool} failed", tool);
        else Log.Warning("MCP tool {Tool} refused: {Message}", tool, exception.Message);
    }

    private sealed class McpToolCall(McpTool tool, McpToolRequest request)
    {
        public McpTool Tool { get; } = tool;

        public McpToolRequest Request { get; } = request;

        public McpBoundArguments Arguments { get; set; }

        public BoundOperation Bound { get; set; }

        public SquidResponse Response { get; set; }

        /// <summary>The secret slots a request state brought back (McpToolInvoker.Secrets.cs).</summary>
        public List<McpSecretStateSlot> AskedSlots { get; } = [];
    }
}
