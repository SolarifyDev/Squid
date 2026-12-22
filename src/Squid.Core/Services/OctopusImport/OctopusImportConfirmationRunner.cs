using Squid.Core.Services.Authorization;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.OctopusImport.Exceptions;
using Squid.Core.Services.OctopusImport.Secrets;
using Squid.Message.Enums.OctopusImport;
using Squid.Message.Models.OctopusImport;

namespace Squid.Core.Services.OctopusImport;

public sealed partial class OctopusImportConfirmationRunner(IOctopusImportSessionDataProvider sessionDataProvider, IOctopusImportSessionService sessionService, IAuthorizationService authorizationService, IOctopusImportPlanningPipeline planningPipeline, IOctopusImportConfirmationOrchestrator confirmationOrchestrator, ISquidBackgroundJobClient backgroundJobClient, IOctopusImportTemporaryUploadSettings temporaryUploadSettings, IOctopusImportTemporaryUploadStore uploadStore, IOctopusImportExportSecretStore secretStore = null, IOctopusExportSecretsAccessor secretsAccessor = null) : IOctopusImportConfirmationRunner
{
    private RunContext _ctx;

    public Task<OctopusImportConfirmationOutcome> RunAsync(Guid sessionId, int spaceId, int ownerUserId, CancellationToken ct = default) => RunAsync(sessionId, spaceId, ownerUserId, null, ct);

    public async Task<OctopusImportConfirmationOutcome> RunAsync(Guid sessionId, int spaceId, int ownerUserId, byte[] admittedDataVersion, CancellationToken ct)
    {
        _ctx = new RunContext(sessionId, spaceId, ownerUserId, admittedDataVersion);

        try
        {
            await LoadOwnedSessionAsync(ct).ConfigureAwait(false);

            if (IsSettled()) return await CurrentOutcomeAsync(ct).ConfigureAwait(false);

            await EnsureConfirmableAsync(ct).ConfigureAwait(false);
            await EnsureEveryProjectReachedAsync(ct).ConfigureAwait(false);
            await BuildSnapshotAsync(ct).ConfigureAwait(false);
            await EnsureImportPermissionsAsync(ct).ConfigureAwait(false);

            return await ConfirmAsync(ct).ConfigureAwait(false);
        }
        catch (OctopusImportConfirmationRejectedException ex)
        {
            return Rejected(ex);
        }
    }

    public async Task<OctopusImportConfirmationOutcome> EnqueueAsync(Guid sessionId, int spaceId, int ownerUserId, CancellationToken ct = default)
    {
        _ctx = new RunContext(sessionId, spaceId, ownerUserId);

        try
        {
            await LoadOwnedSessionAsync(ct).ConfigureAwait(false);

            if (IsSettled()) return await CurrentOutcomeAsync(ct).ConfigureAwait(false);

            await EnsureConfirmableAsync(ct).ConfigureAwait(false);
            EnqueueBackgroundRun();

            return await CurrentOutcomeAsync(ct).ConfigureAwait(false);
        }
        catch (OctopusImportConfirmationRejectedException ex)
        {
            return Rejected(ex);
        }
    }

    // Terminal, or another confirmation already holds it: report the session as it is instead of confirming twice.
    private bool IsSettled() => OctopusImportSessionStateMachine.IsTerminal(_ctx.State) || _ctx.State == OctopusImportSessionState.Importing;

    private async Task<OctopusImportConfirmationOutcome> CurrentOutcomeAsync(CancellationToken ct)
        => new(await sessionService.GetSessionAsync(_ctx.SessionId, _ctx.SpaceId, ct).ConfigureAwait(false));

    private async Task<OctopusImportConfirmationOutcome> ConfirmAsync(CancellationToken ct)
    {
        var request = new OctopusImportConfirmationRequest(_ctx.SessionId, _ctx.SpaceId, _ctx.Snapshot.Graph, _ctx.Snapshot.DependencyPlan, _ctx.ValidatedPlan.PreviewPlan) { ValidatedDataVersion = _ctx.Session.DataVersion };
        var session = await confirmationOrchestrator.ConfirmAsync(request, ct).ConfigureAwait(false);

        _ctx.Confirmed = session;

        EnsureNotValidatedAgain(session, request.AttemptId);

        return new OctopusImportConfirmationOutcome(session);
    }

    // Still Validated after the confirmation: either this attempt imported nothing and returned the session (retryable, with its
    // failure), or the plan was validated again after it was read here, so the read plan was never admitted (superseded).
    private static void EnsureNotValidatedAgain(OctopusImportSessionDto session, Guid attemptId)
    {
        if (session?.State != OctopusImportSessionState.Validated) return;

        if (session.LastConfirmationFailure?.AttemptId == attemptId)
            throw new OctopusImportConfirmationRejectedException(RetryableMessage(session.LastConfirmationFailure), OctopusImportConfirmationDiagnosticCodes.ConfirmationRetryable);

        throw new OctopusImportConfirmationRejectedException("The preview plan was validated again while this import was starting, so nothing was imported. Import again to import the latest validated plan.", OctopusImportConfirmationDiagnosticCodes.ConfirmationSuperseded);
    }

    private static string RetryableMessage(OctopusImportConfirmationFailureDto failure)
    {
        var cause = failure.Diagnostics.FirstOrDefault()?.Message;

        return $"The import was rolled back and nothing was imported{(string.IsNullOrWhiteSpace(cause) ? "." : $": {cause}")} Import again to retry the same plan.";
    }

    // The job reopens a scope as the owner: Hangfire scopes run as the internal user, which owns no import session. It carries the data
    // version confirmed here, so a job requeued after its server died never imports a plan validated after this one.
    private void EnqueueBackgroundRun()
    {
        var (sessionId, spaceId, ownerUserId, admittedDataVersion) = (_ctx.SessionId, _ctx.SpaceId, _ctx.OwnerUserId, _ctx.Session.DataVersion);

        backgroundJobClient.Enqueue<IOctopusImportConfirmationJob>(job => job.RunAsOwnerAsync(sessionId, spaceId, ownerUserId, admittedDataVersion, CancellationToken.None));
    }

    private OctopusImportConfirmationOutcome Rejected(OctopusImportConfirmationRejectedException ex)
    {
        // The session the confirmation left (Validated again, with why it imported nothing), or the one read before it ran.
        var session = _ctx.Confirmed ?? new OctopusImportSessionDto { SessionId = _ctx.SessionId, DestinationSpaceId = _ctx.SpaceId, State = _ctx.State };
        var rejection = new OctopusImportDiagnosticDto { Severity = OctopusImportCompatibilitySeverity.Blocker, Code = ex.Code, Message = ex.Message };

        return new OctopusImportConfirmationOutcome(session, rejection);
    }
}
