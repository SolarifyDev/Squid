using Squid.Core.Persistence.Db;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Assistant.Writes;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Errors;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Plans.Previewers;
using Squid.Core.Settings.Plans;
using Squid.Message.Models.Plans;
using Squid.Message.Requests.Plans;

namespace Squid.Core.Services.Plans;

/// <summary>
/// Previews a plan. Each operation is bound to its message, marked for a dry run and sent through the whole pipe as the caller and as a
/// submitted call, so the AI-agent gate checks it like a top-level call (space, authorization, validation, the gate, idempotency): the dry-run
/// step stops it right before its handler, so nothing runs and the unit of work saves nothing. What refused it becomes a blocker; its targets,
/// the permissions it needs and, for an update or delete, the diff against the current resource are read without writing. An operation that
/// passed the pipeline and has an <see cref="Previewers.IOperationPreviewer"/> also gets its command's own read-only checks (a rich preview).
/// A plan without blockers gets a token binding the caller, the request and the current state. Applying checks that token and runs the same
/// operations for real, each as a submitted call of its own (PlanService.Apply.cs).
/// </summary>
public partial class PlanService(IOperationBinder binder, IMediator mediator, IDryRunScope dryRun, IAgentCallContext callContext, IResourceScopeResolverRegistry scopeResolvers, IAuthorizationService authorization, ICurrentUser currentUser, IRequestProvenanceAccessor provenance, ICallerOriginAccessor origin, IResourceStateStamps stamps, PlanRequestHash requestHash, PlanTokenCodec tokens, PlanSetting setting, IEnumerable<IOperationPreviewer> previewers, IProtectedEnvironmentReasons protectedEnvironments, IAppliedPlans appliedPlans, IRepository repository, IUnitOfWork unitOfWork, IEventService events, IPlanSecretResolver secrets, IAgentRiskGate agentGate, IPlanApprovals approvals, IPlanApprovalRequesters requesters, IPersonBehindCall person, IAssistantRunAccessor assistantRun, IAssistantWritePolicy assistantWrites, IFaultReader faults) : IPlanService
{
    public async Task<PlanDto> PreviewAsync(CreatePlanRequest request, CancellationToken ct)
    {
        _ctx = BuildContext(request);

        await PreviewOperationsAsync(ct).ConfigureAwait(false);
        await FingerprintStateAsync(ct).ConfigureAwait(false);

        return BuildPlan();
    }

    private static PlanContext BuildContext(CreatePlanRequest request) => new() { SpaceId = request.SpaceId ?? 0, Operations = request.Operations ?? [], Now = DateTimeOffset.UtcNow };

    private async Task PreviewOperationsAsync(CancellationToken ct)
    {
        var earlierRefs = new Dictionary<string, Type>(StringComparer.Ordinal);

        foreach (var operation in _ctx.Operations)
        {
            var op = new OperationContext { Operation = operation, Index = _ctx.Previews.Count, Preview = new PlanOperationPreviewDto { Ref = operation.Ref, OperationId = operation.OperationId } };

            _ctx.Previews.Add(op.Preview);

            await PreviewOperationAsync(op, earlierRefs, ct).ConfigureAwait(false);

            _ctx.TakesPersonsDecision |= PersonsDecisionsOf(op.Bound).Count > 0;

            if (op.Stamp != null) _ctx.OperationStamps[_ctx.Previews.Count - 1] = op.Stamp;

            if (!string.IsNullOrEmpty(operation.Ref)) earlierRefs[operation.Ref] = ResultDataTypeOf(op.Bound?.ResponseType);
        }
    }

    // The T of the SquidResponse<T> an operation answers: what a later reference into its result is read against.
    private static Type ResultDataTypeOf(Type responseType)
    {
        for (var type = responseType; type != null; type = type.BaseType)
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Squid.Message.Response.SquidResponse<>)) return type.GetGenericArguments()[0];

        return null;
    }

    private PlanDto BuildPlan()
    {
        var risk = PlanRisk();
        var token = IssueToken(risk);

        return new PlanDto { Token = token?.Text, ExpiresAt = token?.ExpiresAt, Risk = risk, RequiresConfirmation = RequiresConfirmation(risk) || _ctx.TakesPersonsDecision, StateFingerprint = _ctx.StateFingerprint, Operations = _ctx.Previews, SecretsNeeded = _ctx.SecretsNeeded, AssistantRefusals = AssistantRefusals() };
    }
}
