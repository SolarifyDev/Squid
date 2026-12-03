using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Messaging;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Message.Commands.Plans;
using Squid.Message.Enums.Events;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.AiAgents;
using Squid.Message.Models.Events;
using Squid.Message.Models.Plans;
using Squid.Message.Response;

namespace Squid.Core.Services.Plans;

public partial class PlanService
{
    private static readonly JsonSerializerOptions ResultOptions = new(JsonSerializerDefaults.Web);

    /// <summary>The <c>Idempotency-Key</c> operation <paramref name="index"/> of plan <paramref name="planId"/> is sent with: its own, never the key of the apply call around it, and the same on every apply of the plan, so a resumed plan replays what already ran.</summary>
    public static string OperationIdempotencyKey(string planId, int index) => $"plan:{planId}:{index}";

    public async Task<ApplyPlanResultDto> ApplyAsync(ApplyPlanCommand command, CancellationToken ct)
    {
        EnsureNotApplyingAlready();

        try
        {
            return await ApplyPlanAsync(command, ct).ConfigureAwait(false);
        }
        finally
        {
            _applying = false;
        }
    }

    // Each check refuses before anything runs; the token is taken last, so a refused apply (a missing confirmation included) leaves it as it was.
    // Once taken, the outcome is recorded whatever happens, cancellation included.
    private async Task<ApplyPlanResultDto> ApplyPlanAsync(ApplyPlanCommand command, CancellationToken ct)
    {
        _ctx = BuildContext(command);

        ReadToken(command.Token);
        EnsureIssuedToCaller();
        EnsureRequestUnchanged();
        BindAsPreviewed();
        await FindEarlierApplyAsync(ct).ConfigureAwait(false);
        await EnsureStateUnchangedAsync(ct).ConfigureAwait(false);
        await EnsureConfirmedAsync(command, ct).ConfigureAwait(false);
        await TakeTokenAsync(ct).ConfigureAwait(false);

        try
        {
            await RunOperationsAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            await RecordOutcomeAsync(command).ConfigureAwait(false);
        }

        return Outcome();
    }

    private static PlanContext BuildContext(ApplyPlanCommand command) => new() { SpaceId = command.SpaceId ?? 0, Operations = command.Operations ?? [], Now = DateTimeOffset.UtcNow };

    private void EnsureNotApplyingAlready()
    {
        if (_applying)
            throw new PlanNestedApplyException();

        _applying = true;
    }

    // ── Checks ──────────────────────────────────────────────────────────────

    private void ReadToken(string token) => _ctx.Token = tokens.Read(token, _ctx.Now);

    private void EnsureIssuedToCaller()
    {
        if (currentUser.Id is not { } userId)
            throw new PlanTokenInvalidException();

        PlanTokenCodec.EnsureIssuedTo(_ctx.Token, userId, provenance.Current.ApiKeyId, _ctx.SpaceId);
    }

    private void EnsureRequestUnchanged()
    {
        var sent = Encoding.ASCII.GetBytes(requestHash.Of(_ctx.SpaceId, _ctx.Operations));

        if (!CryptographicOperations.FixedTimeEquals(sent, Encoding.ASCII.GetBytes(_ctx.Token.RequestHash ?? string.Empty)))
            throw new PlanRequestMismatchException();
    }

    // Every operation bound as the preview bound it (a reference to an earlier result as a placeholder). The request is the one previewed, so
    // it bound then; one that no longer binds means the server changed under the plan.
    private void BindAsPreviewed()
    {
        foreach (var operation in _ctx.Operations) _ctx.Previewed.Add(BindAsPreviewed(operation));
    }

    private BoundOperation BindAsPreviewed(PlanOperationDto operation)
    {
        try
        {
            var bound = binder.Bind(operation);

            AssignSpace(bound.Message);

            return bound;
        }
        catch (PlanOperationRejectedException)
        {
            throw new PlanDriftedException();
        }
    }

    private async Task FindEarlierApplyAsync(CancellationToken ct) => _ctx.Earlier = await appliedPlans.FindAsync(_ctx.Token, ct).ConfigureAwait(false);

    // Until an operation completed, the whole state is checked against the token. Once some did, they changed state themselves: what the
    // operations still to run name (and no completed one does) is checked against the state the token was first taken with.
    private Task EnsureStateUnchangedAsync(CancellationToken ct) => _ctx.Earlier?.CompletedOperations.Count > 0 ? EnsureStateToRunUnchangedAsync(ct) : EnsureWholeStateUnchangedAsync(ct);

    private async Task EnsureWholeStateUnchangedAsync(CancellationToken ct)
    {
        foreach (var bound in _ctx.Previewed) _ctx.Named.AddRange(NamedBy(bound.Message));

        await FingerprintStateAsync(ct).ConfigureAwait(false);

        if (_ctx.StateFingerprint != _ctx.Token.StateFingerprint)
            throw new PlanDriftedException();
    }

    private async Task EnsureStateToRunUnchangedAsync(CancellationToken ct)
    {
        var completed = _ctx.Earlier.CompletedOperations;
        var changedByThePlan = Enumerable.Range(0, _ctx.Previewed.Count).Where(completed.Contains).SelectMany(i => NamedBy(_ctx.Previewed[i].Message)).ToHashSet();
        var toRun = Enumerable.Range(0, _ctx.Previewed.Count).Where(i => !completed.Contains(i)).SelectMany(i => NamedBy(_ctx.Previewed[i].Message)).Where(n => !changedByThePlan.Contains(n));
        var taken = _ctx.Earlier.TakenState.ToDictionary(r => (r.Kind, r.Id), r => r.Stamp);
        var now = await StampAsync(toRun, ct).ConfigureAwait(false);

        if (now.Any(r => !taken.TryGetValue((r.Kind, r.Id), out var stamp) || stamp != r.Stamp))
            throw new PlanDriftedException();
    }

    private static IEnumerable<(Squid.Message.Enums.ResourceKind Kind, int Id)> NamedBy(object message) => MessageScopeDeclarations.For(message.GetType()).SelectMany(declaration => MessageScopeDeclarations.ReadIds(declaration, message).Select(id => (declaration.Kind, id)));

    private async Task EnsureConfirmedAsync(ApplyPlanCommand command, CancellationToken ct)
    {
        if (!_ctx.Token.RequiresConfirmation || IsConfirmed(command)) return;

        throw new PlanConfirmationRequiredException(await BuildConfirmationAsync(ct).ConfigureAwait(false));
    }

    // Bound to this plan: a confirmation names the plan's id, so a client cannot confirm every plan it applies by one fixed flag.
    private bool IsConfirmed(ApplyPlanCommand command) => string.Equals(command.ConfirmedPlanId, _ctx.Token.Id, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(command.ConfirmationMethod);

    private async Task TakeTokenAsync(CancellationToken ct)
    {
        _ctx.HeldLock = _ctx.Resuming ? await appliedPlans.TryResumeAsync(_ctx.Token, ct).ConfigureAwait(false) : await appliedPlans.TryTakeAsync(_ctx.Token, _ctx.Stamped, ct).ConfigureAwait(false);

        if (_ctx.HeldLock == null)
            throw new PlanApplyInProgressException(_ctx.Token.Id);
    }

    // ── Confirmation ────────────────────────────────────────────────────────

    // What a person confirms is computed here, from the server's own view of the resources, never from anything the client describes.
    private async Task<PlanConfirmationDto> BuildConfirmationAsync(CancellationToken ct)
    {
        var operations = new List<PlanOperationSummaryDto>();

        for (var index = 0; index < _ctx.Operations.Count; index++) operations.Add(await SummarizeAsync(index, ct).ConfigureAwait(false));

        return new PlanConfirmationDto { PlanId = _ctx.Token.Id, Risk = _ctx.Token.Risk, ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(_ctx.Token.ExpiresAt), Operations = operations };
    }

    // The operation previewed again as the caller, as the preview did: dry-run through the pipe (the rich preview and the protected-environment
    // reasons only follow when every check passed), its targets and its diff. A refusal found here is left to the apply, which sends it for real.
    private async Task<PlanOperationSummaryDto> SummarizeAsync(int index, CancellationToken ct)
    {
        var operation = _ctx.Operations[index];
        var type = _ctx.Previewed[index].Message.GetType();
        var op = new OperationContext { Operation = operation, Bound = _ctx.Previewed[index], Preview = new PlanOperationPreviewDto { Ref = operation.Ref, OperationId = operation.OperationId, Message = type.Name } };

        await DryRunAsync(op, ct).ConfigureAwait(false);
        await ResolveTargetsAsync(op, ct).ConfigureAwait(false);
        await DiffAsync(op, ct).ConfigureAwait(false);
        await PreviewRichAsync(op, ct).ConfigureAwait(false);
        await ReportProtectedEnvironmentsAsync(op, ct).ConfigureAwait(false);

        return new PlanOperationSummaryDto { Ref = operation.Ref, OperationId = operation.OperationId, Summary = MessageMetadata.SummaryOf(type), Risk = MessageMetadata.RiskOf(type), RiskReasons = op.Preview.RiskReasons, Targets = op.Preview.Targets, Diff = op.Preview.Diff };
    }

    // ── Operations ──────────────────────────────────────────────────────────

    private async Task RunOperationsAsync(CancellationToken ct)
    {
        for (var index = 0; index < _ctx.Operations.Count; index++)
        {
            var failedBefore = _ctx.OperationResults.Any(r => r.Status == PlanOperationStatus.Failed);

            if (!failedBefore && !await HoldTokenAsync(ct).ConfigureAwait(false)) return;

            _ctx.OperationResults.Add(failedBefore ? Result(index, PlanOperationStatus.NotRun) : await RunOperationAsync(index, ct).ConfigureAwait(false));
        }
    }

    // False when this apply ran past its lock and another took the token over to resume the plan: that one runs the rest, this one stops.
    private async Task<bool> HoldTokenAsync(CancellationToken ct)
    {
        _ctx.HeldLock = await appliedPlans.HoldAsync(_ctx.Token, _ctx.HeldLock!.Value, ct).ConfigureAwait(false);
        _ctx.Superseded = _ctx.HeldLock == null;

        if (_ctx.Superseded) Log.Warning("Plan {PlanId} was taken over by another apply while this one ran; this one stops", _ctx.Token.Id);

        return !_ctx.Superseded;
    }

    // A cancellation of this very call interrupts the plan; anything else an operation throws (a timeout of its own included) fails that operation.
    private async Task<PlanOperationResultDto> RunOperationAsync(int index, CancellationToken ct)
    {
        try
        {
            var bound = BindResolved(index);
            var response = await SendSubmittedAsync(bound, new AgentCallCredentials(OperationIdempotencyKey(_ctx.Token.Id, index)), ct).ConfigureAwait(false);

            return Applied(index, EnsureSucceeded(response));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            DiscardUnsavedChanges();

            Log.Warning("Operation {Index} ({OperationId}) of plan {PlanId} failed: {Reason}", index, _ctx.Operations[index].OperationId, _ctx.Token.Id, ex.Message);

            return Result(index, PlanOperationStatus.Failed, errors: ErrorsOf(ex));
        }
    }

    private BoundOperation BindResolved(int index)
    {
        var resolved = PlanReferences.Resolve(_ctx.Operations[index], _ctx.Previewed[index].Message.GetType(), _ctx.Results);
        var bound = binder.Bind(resolved);

        AssignSpace(bound.Message);

        return bound;
    }

    // Declared submitted with its own key, so the gate, idempotency and validation treat it as a call of its own, not as part of the apply call.
    private async Task<object> SendSubmittedAsync(BoundOperation bound, AgentCallCredentials credentials, CancellationToken ct)
    {
        callContext.Submit(bound.Message, credentials);

        try
        {
            return await MediatorDispatch.SendAsync(mediator, bound.Message, bound.ResponseType, ct).ConfigureAwait(false);
        }
        finally
        {
            callContext.Exit(bound.Message);
        }
    }

    // A handler that answers a failure in its envelope instead of throwing failed all the same; the pipeline saw a normal answer, so whatever it
    // wrote was saved with it and is not undone.
    private static object EnsureSucceeded(object response)
    {
        if (response is SquidResponse { Code: >= System.Net.HttpStatusCode.BadRequest } envelope)
            throw new PlanOperationRejectedException(PlanIssueCodes.Rejected, $"{envelope.Msg ?? $"The operation answered {(int)envelope.Code}"} (it answered a failure without throwing, so anything it wrote was saved)");

        return DataOf(response);
    }

    private PlanOperationResultDto Applied(int index, object data)
    {
        var reference = _ctx.Operations[index].Ref;

        if (!string.IsNullOrEmpty(reference)) _ctx.Results[reference] = data == null ? null : JsonSerializer.SerializeToNode(data, data.GetType(), ResultOptions);

        return Result(index, PlanOperationStatus.Applied, data);
    }

    // What an operation that threw left tracked but unsaved must not ride along with the next save of this scope (the next operation's, or the event's).
    private void DiscardUnsavedChanges()
    {
        repository.ClearChangeTracker();
        unitOfWork.ShouldSaveChanges = false;
    }

    private static List<PlanIssueDto> ErrorsOf(Exception exception)
    {
        if (exception is PlanOperationRejectedException rejected) return rejected.Issues.ToList();

        var errors = PlanIssues.Of(exception, []).Blockers;

        // As the exception filter answers a direct call: the inner failure (a database refusal, say) is the part that explains it.
        if (exception.InnerException != null && errors.Count == 1) errors[0].Message = $"{exception.Message} → {exception.InnerException.Message}";

        return errors;
    }

    private PlanOperationResultDto Result(int index, PlanOperationStatus status, object data = null, List<PlanIssueDto> errors = null) => new() { Ref = _ctx.Operations[index].Ref, OperationId = _ctx.Operations[index].OperationId, Status = status, Data = data, Errors = errors ?? [] };

    // ── Outcome ─────────────────────────────────────────────────────────────

    private bool Interrupted => _ctx.OperationResults.Count < _ctx.Operations.Count;

    private ApplyPlanResultDto Outcome() => new() { PlanId = _ctx.Token.Id, Status = StatusOf(), Operations = _ctx.OperationResults.Concat(Enumerable.Range(_ctx.OperationResults.Count, _ctx.Operations.Count - _ctx.OperationResults.Count).Select(i => Result(i, PlanOperationStatus.NotRun))).ToList() };

    private PlanApplyStatus StatusOf()
    {
        if (Interrupted) return PlanApplyStatus.Interrupted;

        if (_ctx.OperationResults.All(r => r.Status == PlanOperationStatus.Applied)) return PlanApplyStatus.Applied;

        return _ctx.OperationResults.Any(r => r.Status == PlanOperationStatus.Applied) ? PlanApplyStatus.PartiallyApplied : PlanApplyStatus.Failed;
    }

    // Runs whatever ended the operations, a cancellation included, so it never takes the call's token: the event is saved here rather than with
    // the call (which saves nothing when it throws), and the token's lock is let go so the plan can be resumed. Neither may replace what ended
    // the operations, nor stop the other, so each logs its own failure instead of throwing it.
    private async Task RecordOutcomeAsync(ApplyPlanCommand command)
    {
        await TryRecordEventAsync(command).ConfigureAwait(false);
        await TryFinishAsync().ConfigureAwait(false);
    }

    private async Task TryRecordEventAsync(ApplyPlanCommand command)
    {
        try
        {
            if (Interrupted) DiscardUnsavedChanges();

            await events.RecordAsync(new RecordEventRequest { Category = EventCategory.AgentPlanApplied, SpaceId = _ctx.SpaceId, References = AppliedReferences(command, Outcome()) }, CancellationToken.None).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);

            unitOfWork.ShouldSaveChanges = false;
        }
        catch (Exception ex)
        {
            DiscardUnsavedChanges();

            Log.Error(ex, "Could not record the outcome of plan {PlanId}", _ctx.Token.Id);
        }
    }

    // An apply that was taken over leaves the token to the one that took it.
    private async Task TryFinishAsync()
    {
        if (_ctx.Superseded) return;

        try
        {
            if (!await appliedPlans.FinishAsync(_ctx.Token, _ctx.HeldLock!.Value, CancellationToken.None).ConfigureAwait(false))
                Log.Warning("Plan {PlanId} was taken over by another apply before this one finished; the token is left to it", _ctx.Token.Id);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not let go of plan {PlanId}; it can be resumed once its lock expires", _ctx.Token.Id);
        }
    }

    private PlanAppliedEventReferences AppliedReferences(ApplyPlanCommand command, ApplyPlanResultDto result) => new()
    {
        PlanId = _ctx.Token.Id,
        Status = result.Status.ToString(),
        Risk = _ctx.Token.Risk.ToString(),
        ConfirmationRequired = _ctx.Token.RequiresConfirmation,
        ConfirmationMethod = string.IsNullOrWhiteSpace(command.ConfirmationMethod) ? null : command.ConfirmationMethod,
        Origin = origin.Current.ToString(),
        Resumed = _ctx.Resuming,
        Superseded = _ctx.Superseded,
        Operations = result.Operations.Select((r, i) => new PlanAppliedOperationReference(r.Ref, r.OperationId, MessageMetadata.SummaryOf(_ctx.Previewed[i].Message.GetType()), r.Status.ToString())).ToList()
    };
}
