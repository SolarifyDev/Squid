using Squid.Core.Middlewares.Authorization;
using Squid.Core.Middlewares.DryRun;
using Squid.Core.Middlewares.SpaceScope;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Common.Exceptions;
using Squid.Core.Services.Messaging;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Services.Plans.Previewers;
using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Plans;
using Squid.Message.Response;

namespace Squid.Core.Services.Plans;

public partial class PlanService
{
    // ── One operation ───────────────────────────────────────────────────────

    private async Task PreviewOperationAsync(OperationContext op, IReadOnlyDictionary<string, Type> earlierRefs, CancellationToken ct)
    {
        try
        {
            EnsureUnambiguous(op);
            EnsureReferencesPointBack(op, earlierRefs);
            EnsureNoSecretReferences(op, earlierRefs);
            FindSecrets(op);
            Bind(op);
            EnsurePlannable(op);
            EnsureSecretsInSecretFields(op);
            EnsureNoWrittenOutSecrets(op);
            AssignSpace(op.Bound.Message);
            Describe(op);

            await AskForSecretsAsync(op, ct).ConfigureAwait(false);
            await DryRunAsync(op, ct).ConfigureAwait(false);
            DeferSecretFieldIssues(op);
            await ResolveTargetsAsync(op, ct).ConfigureAwait(false);
            await CheckPermissionsAsync(op, ct).ConfigureAwait(false);
            await DiffAsync(op, ct).ConfigureAwait(false);
            await PreviewRichAsync(op, ct).ConfigureAwait(false);
            await ReportProtectedEnvironmentsAsync(op, ct).ConfigureAwait(false);
            await StampAsync(op, ct).ConfigureAwait(false);
        }
        catch (PlanOperationRejectedException rejected)
        {
            op.Preview.Blockers.AddRange(rejected.Issues);
        }

        op.Preview.Outcome = OutcomeOf(op.Preview);
    }

    private static void EnsureReferencesPointBack(OperationContext op, IReadOnlyDictionary<string, Type> earlierRefs)
    {
        var issues = PlanReferences.Validate(op.Operation, earlierRefs.Keys.ToHashSet(StringComparer.Ordinal));

        if (issues.Count > 0)
            throw new PlanOperationRejectedException(issues);
    }

    // A reference into a secret of an earlier result is refused now when the result's type says so; one the values decide is refused at apply.
    private static void EnsureNoSecretReferences(OperationContext op, IReadOnlyDictionary<string, Type> earlierRefs)
    {
        var issues = PlanReferences.SecretReferences(op.Operation, earlierRefs);

        if (issues.Count > 0)
            throw new PlanOperationRejectedException(issues);
    }

    private void Bind(OperationContext op)
    {
        op.Bound = binder.Bind(PlanSecrets.WithPlaceholders(op.Operation));

        op.Preview.Message = op.Bound.Message.GetType().Name;
    }

    private static void EnsurePlannable(OperationContext op)
    {
        var type = op.Bound.Message.GetType();

        if (op.Bound.Message is not ICommand)
            throw new PlanOperationRejectedException(PlanIssueCodes.ReadsAreNotPlanned, $"{op.Operation.OperationId} reads; call it directly, a plan only holds changes");

        // The binder already bound it from a canonical operation; what is left of IPlannableOperations is what the command declares.
        if (PlannableMessages.DeclaredReason(type) is { } declared)
            throw new PlanOperationRejectedException(PlanIssueCodes.OperationNotPlannable, $"{op.Operation.OperationId} cannot be planned: {declared}");
    }

    // A message of the plan's space is filled with it (a project's or a channel's space in its body too); one that names another space is
    // refused, since a plan works in one space.
    private void AssignSpace(object message)
    {
        if (message is not ISpaceScoped scoped || !MessageSpaces.CanAssign(message.GetType())) return;

        var current = scoped.SpaceId ?? 0;

        if (current == 0 && _ctx.SpaceId > 0) MessageSpaces.Assign(message, _ctx.SpaceId);

        if (current != 0 && current != _ctx.SpaceId)
            throw new PlanOperationRejectedException(PlanIssueCodes.SpaceMismatch, $"The operation names space {current} but the plan works in space {_ctx.SpaceId}; send every operation of a plan to one space");
    }

    private static void Describe(OperationContext op)
    {
        var type = op.Bound.Message.GetType();

        op.Preview.Summary = MessageMetadata.SummaryOf(type);
        op.Preview.Risk = MessageMetadata.RiskOf(type);
        op.Preview.Deferred.AddRange(op.Bound.References.Select(r => new PlanIssueDto { Code = PlanIssueCodes.UnresolvedReference, Field = r.Field, Message = $"Refers to the result of '{r.Ref}'; the checks on this field run when the plan is applied" }));
    }

    private static PlanOperationOutcome OutcomeOf(PlanOperationPreviewDto preview)
    {
        if (preview.Blockers.Count > 0) return PlanOperationOutcome.Blocked;

        return preview.Deferred.Count > 0 ? PlanOperationOutcome.Deferred : PlanOperationOutcome.Ready;
    }

    // ── Dry run ─────────────────────────────────────────────────────────────

    private async Task DryRunAsync(OperationContext op, CancellationToken ct)
    {
        var failure = await SendMarkedAsync(op.Bound, ct).ConfigureAwait(false);

        op.Halted = failure is DryRunHaltException;

        if (op.Halted) return;

        if (failure == null)
            throw new InvalidOperationException($"{op.Preview.Message} reached its handler during a preview: the dry-run step is missing from the pipe");

        var (blockers, deferred) = PlanIssues.Of(failure, op.Bound.References);

        if (faults.Read(failure) is { } fault)
        {
            Log.Error(failure, "The checks of {Message} failed; the operation is blocked", op.Preview.Message);

            blockers[0].Message = fault;
        }

        op.Preview.Blockers.AddRange(blockers);
        op.Preview.Deferred.AddRange(deferred);
    }

    // Declared submitted, so the AI-agent gate checks the operation as if the caller had sent it directly, not as part of the plan request.
    private async Task<Exception> SendMarkedAsync(BoundOperation bound, CancellationToken ct)
    {
        dryRun.Mark(bound.Message);
        PlanReferences.MarkDeferred(bound.Message, bound.References);
        callContext.Submit(bound.Message);

        try
        {
            await MediatorDispatch.SendAsync(mediator, bound.Message, bound.ResponseType, ct).ConfigureAwait(false);

            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex;
        }
        finally
        {
            dryRun.Unmark(bound.Message);
            PlanReferences.UnmarkDeferred(bound.Message);
            callContext.Exit(bound.Message);
        }
    }

    // ── Targets and permissions ─────────────────────────────────────────────

    private async Task ResolveTargetsAsync(OperationContext op, CancellationToken ct)
    {
        var targets = await PlanTargets.ResolveAsync(scopeResolvers, op.Bound.Message, ct).ConfigureAwait(false);

        op.Preview.Targets.AddRange(targets);
        _ctx.Named.AddRange(targets.Select(t => (t.Kind, t.Id)));
    }

    private async Task CheckPermissionsAsync(OperationContext op, CancellationToken ct)
    {
        var message = op.Bound.Message;
        var deferredRunbookContext = PlanReferences.HasDeferredRunbookContext(message, op.Bound.References);
        var permissions = message.GetType().GetCustomAttributes<RequiresPermissionAttribute>(true)
            .Where(a => currentUser.Id is not { } id || !AuthorizationSpecification<IReceiveContext<IMessage>>.IsWaived(a, message, id))
            .Select(a => a.ForMessage(message, deferredRunbookContext)).Distinct();
        var placements = op.Preview.Targets.SelectMany(t => t.Placements).Distinct().ToList();

        foreach (var permission in permissions)
            op.Preview.Permissions.Add(new PlanPermissionCheckDto { Permission = permission.ToString(), Granted = await IsGrantedAsync(permission, (message as ISpaceScoped)?.SpaceId, placements, ct).ConfigureAwait(false) });
    }

    private async Task<bool> IsGrantedAsync(Permission permission, int? spaceId, IReadOnlyList<ResourceScopeTarget> placements, CancellationToken ct)
    {
        if (currentUser.Id is not { } userId) return false;

        var result = await authorization.CheckPermissionAsync(new PermissionCheckRequest { UserId = userId, Permission = permission, SpaceId = spaceId, Targets = placements }, ct).ConfigureAwait(false);

        return result.IsAuthorized;
    }

    // ── Diff ────────────────────────────────────────────────────────────────

    private async Task DiffAsync(OperationContext op, CancellationToken ct)
    {
        if (op.Bound.Creates) return;

        op.Preview.Diff = await ReadDiffAsync(op.Bound, ct).ConfigureAwait(false);
    }

    private async Task<PlanDiffDto> ReadDiffAsync(BoundOperation bound, CancellationToken ct)
    {
        if (bound.ReadCounterpart is not { } read) return PlanDiff.Unavailable(PlanDiffDto.NoReadCounterpart);

        if (read.References.Count > 0) return PlanDiff.Unavailable(PlanDiffDto.UnresolvedReference);

        AssignSpace(read.Message);

        var (current, unavailable) = await ReadCurrentAsync(read, ct).ConfigureAwait(false);

        return unavailable != null ? PlanDiff.Unavailable(unavailable) : PlanDiff.Compute(current, bound.Message, bound.RouteProperties, bound.Deletes);
    }

    private async Task<(object Current, string Unavailable)> ReadCurrentAsync(BoundOperation read, CancellationToken ct)
    {
        try
        {
            var response = await MediatorDispatch.SendAsync(mediator, read.Message, read.ResponseType, ct).ConfigureAwait(false);
            var data = DataOf(response);

            return data == null ? (null, PlanDiffDto.NotFound) : (data, null);
        }
        catch (Exception ex) when (ex is PermissionDeniedException or CrossSpaceAccessDeniedException)
        {
            return (null, PlanDiffDto.ReadDenied);
        }
        catch (Exception ex) when (ex is ResourceNotFoundException or IResourceNotFoundException)
        {
            return (null, PlanDiffDto.NotFound);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Could not read the current {Message} for a plan diff", read.Message.GetType().Name);

            return (null, PlanDiffDto.ReadFailed);
        }
    }

    // ── Rich preview ────────────────────────────────────────────────────────

    // Only after every check of the pipeline passed: a previewer reads with the service's rights, so a caller the pipeline refused learns nothing
    // from it. A previewer that fails blocks its own operation only; the other operations of the plan preview as usual.
    private async Task PreviewRichAsync(OperationContext op, CancellationToken ct)
    {
        op.Preview.Details.AddRange(PersonsDecisionsOf(op.Bound).Select(PersonText.Detail));

        if (!op.Halted || PreviewerOf(op.Bound.Message.GetType()) is not { } previewer) return;

        try
        {
            op.EnvironmentIds.AddRange(await previewer.PreviewAsync(op.Bound.Message, op.Preview, ct).ConfigureAwait(false));
            op.Preview.Completeness = PreviewCompleteness.Rich;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "The rich preview of {Message} failed; the operation is blocked", op.Preview.Message);

            op.Preview.Rich = null;
            op.Preview.Blockers.Add(PlanIssues.PreviewFailed(op.Preview.Message));
        }
    }

    private IOperationPreviewer PreviewerOf(Type messageType) => previewers.SingleOrDefault(p => p.MessageType == messageType);

    // Only an operation every check let through gets a token, so only its state is stamped.
    private async Task StampAsync(OperationContext op, CancellationToken ct)
    {
        if (!op.Halted || op.Preview.Blockers.Count > 0) return;

        op.Stamp = await StampOperationAsync(op.Bound, ct).ConfigureAwait(false);
    }

    // ── Protected environments ──────────────────────────────────────────────

    // Every operation the pipeline let through, previewer or not: the environments its targets name or sit in, and those its previewer found,
    // looked up in the spaces its resources really are in as well as the plan's (a plan sent without a space, or naming another, hides nothing).
    private async Task ReportProtectedEnvironmentsAsync(OperationContext op, CancellationToken ct)
    {
        if (!op.Halted) return;

        op.Preview.RiskReasons.AddRange(await protectedEnvironments.OfOperationAsync([_ctx.SpaceId], op.Bound.Message, op.Preview.Targets, op.EnvironmentIds, ct).ConfigureAwait(false));
    }

    private static object DataOf(object response) => response is SquidResponse ? response.GetType().GetProperty(nameof(SquidResponse<object>.Data))?.GetValue(response) : null;
}
