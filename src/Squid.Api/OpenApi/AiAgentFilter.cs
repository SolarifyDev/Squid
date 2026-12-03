using Microsoft.AspNetCore.WebUtilities;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Messaging;
using Squid.Core.Services.Plans;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.AiAgents;
using Squid.Message.Response;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.OpenApi;

/// <summary>
/// <c>x-squid-agent</c>: what an AI agent needs to call the operation, every field answered by the gate's own decision table
/// (<see cref="AgentRiskPolicy.Decide"/>) for that message, so an MCP or CLI generator never guesses and the document cannot drift from what
/// is enforced:
/// <list type="bullet">
/// <item><c>humanOnly</c>: AI agents are always refused (403 HumanOnlyOperation); every other field then says nothing is possible.</item>
/// <item><c>plannable</c>: it can be an operation of a plan (<c>POST api/v2/plans</c>, then <c>/plans/apply</c>), as <see cref="IPlannableOperations"/> answers.</item>
/// <item><c>planRequired</c>: when sending it directly answers 428 PlanRequired — <c>always</c>, <c>bySpacePolicy</c> (a Medium change, unless
/// the space lets agents send it directly), <c>whenTouchingProtectedEnvironment</c>, or <c>never</c>; <c>notAvailable</c> when it would need a plan but cannot be planned (403).</item>
/// <item><c>idempotencyKeyRequired</c>: sending it directly without an <c>Idempotency-Key</c> answers 428 IdempotencyKeyRequired.</item>
/// <item><c>allowedWhenReadOnly</c>: allowed in a space whose agent policy is ReadOnly.</item>
/// </list>
/// A canonical operation an agent can be answered 428 for also documents that response. Absent when the message is unknown (<see cref="OperationMessages"/>).
/// </summary>
public sealed class AiAgentFilter(OperationMessages messages, IPlannableOperations plannable) : IOperationFilter
{
    public const string Extension = "x-squid-agent";

    public const string PlanAlways = "always";

    public const string PlanBySpacePolicy = "bySpacePolicy";

    public const string PlanWhenTouchingProtectedEnvironment = "whenTouchingProtectedEnvironment";

    public const string PlanNever = "never";

    public const string PlanNotAvailable = "notAvailable";

    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (messages.Resolve(context.ApiDescription) is not { } message) return;

        var described = Describe(message.Type, plannable);

        operation.Extensions[Extension] = described;

        if (context.ApiDescription.IsCanonical() && CanAnswer428(described)) operation.Responses.TryAdd(StatusCodes.Status428PreconditionRequired.ToString(), PreconditionRequired(context));
    }

    public static OpenApiObject Describe(Type messageType, IPlannableOperations plannable)
    {
        var humanOnly = MessageMetadata.IsHumanOnly(messageType);
        var facts = DirectFacts(messageType, plannable);

        return new OpenApiObject
        {
            ["humanOnly"] = new OpenApiBoolean(humanOnly),
            ["plannable"] = new OpenApiBoolean(!humanOnly && facts.Kind == AgentCallKind.Direct && facts.Plannable),
            ["planRequired"] = new OpenApiString(humanOnly ? PlanNever : PlanRequirement(facts)),
            ["idempotencyKeyRequired"] = new OpenApiBoolean(!humanOnly && KeyRequired(facts)),
            ["allowedWhenReadOnly"] = new OpenApiBoolean(!humanOnly && AgentRiskPolicy.Decide(facts with { Access = AgentAccess.ReadOnly }) == AgentGateVerdict.Allowed)
        };
    }

    // The message sent by the caller itself in an enabled space, with a key, at its declared risk: the inputs the gate decides a direct call on.
    private static AgentCallFacts DirectFacts(Type messageType, IPlannableOperations plannable)
    {
        var kind = AgentRiskPolicy.KindWhenSent(messageType);
        var risk = AgentRiskPolicy.EffectiveRisk(MessageMetadata.RiskOf(messageType), false);

        return new AgentCallFacts(kind, AgentAccess.Enabled, MediumRiskMode.Plan, risk, kind == AgentCallKind.Direct && plannable.WhyNotPlannable(messageType) == null, true);
    }

    private static string PlanRequirement(AgentCallFacts facts)
    {
        var underPlanMode = AgentRiskPolicy.Decide(facts);
        var underDirectMode = AgentRiskPolicy.Decide(facts with { MediumRiskMode = MediumRiskMode.Direct });
        var whenProtected = AgentRiskPolicy.Decide(facts with { MediumRiskMode = MediumRiskMode.Direct, Risk = Squid.Message.Enums.ChangeRisk.High });

        if (underDirectMode == AgentGateVerdict.NotAvailable) return PlanNotAvailable;

        if (underDirectMode == AgentGateVerdict.PlanRequired) return PlanAlways;

        if (underPlanMode is AgentGateVerdict.PlanRequired or AgentGateVerdict.NotAvailable) return PlanBySpacePolicy;

        return whenProtected is AgentGateVerdict.PlanRequired or AgentGateVerdict.NotAvailable ? PlanWhenTouchingProtectedEnvironment : PlanNever;
    }

    private static bool KeyRequired(AgentCallFacts facts) => Enum.GetValues<MediumRiskMode>().Any(mode => AgentRiskPolicy.Decide(facts with { MediumRiskMode = mode, HasIdempotencyKey = false }) == AgentGateVerdict.IdempotencyKeyRequired);

    private static bool CanAnswer428(OpenApiObject described) => ((OpenApiBoolean)described["idempotencyKeyRequired"]).Value || ((OpenApiString)described["planRequired"]).Value is PlanAlways or PlanBySpacePolicy or PlanWhenTouchingProtectedEnvironment;

    private static OpenApiResponse PreconditionRequired(OperationFilterContext context) => new()
    {
        Description = $"{ReasonPhrases.GetReasonPhrase(StatusCodes.Status428PreconditionRequired)} (AI agents only: errorKind PlanRequired or IdempotencyKeyRequired, see {Extension})",
        Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = context.SchemaGenerator.GenerateSchema(typeof(SquidResponse), context.SchemaRepository) } }
    };
}
