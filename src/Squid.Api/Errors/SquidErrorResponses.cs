using Squid.Core.Services.Packages.Reading.Exceptions;
using Squid.Core.Services.Publishing.Advice.Exceptions;
using System.Net;
using FluentValidation;
using Squid.Core.Services.Account.ApiKeys.Exceptions;
using Squid.Core.Services.Account.Exceptions;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Assistant.Conversations.Exceptions;
using Squid.Core.Services.Assistant.Runners.Exceptions;
using Squid.Core.Services.Assistant.Settings.Exceptions;
using Squid.Core.Services.Assistant.Writes.Exceptions;
using Squid.Api.LiveEvents.Exceptions;
using Squid.Api.Mcp.Exceptions;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Account.Exceptions;
using Squid.Core.Services.Deployments.Certificates.Exceptions;
using Squid.Core.Services.Deployments.ExternalFeeds.Exceptions;
using Squid.Core.Services.Deployments.Process;
using Squid.Core.Services.Deployments.Releases.Exceptions;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Deployments.ServerTask.Exceptions;
using Squid.Core.Services.Deployments.Variables.Exceptions;
using Squid.Core.Services.Idempotency.Exceptions;
using Squid.Core.Services.Machines.Exceptions;
using Squid.Core.Services.OctopusImport.Exceptions;
using Squid.Core.Services.OctopusImport.Rest;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.Storage.Exceptions;
using Squid.Core.Services.Packages.Versioning.Exceptions;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Services.ProjectTriggers.Exceptions;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Secrets.Exceptions;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Core.Services.TargetTags.Exceptions;
using Squid.Message.Models.Plans;
using Squid.Message.Response;

namespace Squid.Api.Errors;

/// <summary>
/// The one mapping from an exception to the <see cref="SquidResponse"/> error envelope (code, msg, errorKind, missingPermission,
/// suggestedRoles, fieldErrors, and the plan summary as data when a confirmation is required). Every surface that answers a failed
/// request uses it, so they cannot drift apart: <c>GlobalExceptionFilter</c> for REST, and any other entry point in this API host.
/// It knows nothing of HTTP: the rules of canonical operations (<see cref="CanonicalErrorRule"/>), response headers and logging stay with the caller;
/// <see cref="RetryAfterSeconds"/> tells the caller how long to ask the client to wait.
/// </summary>
public static class SquidErrorResponses
{
    public static SquidResponse From(Exception exception)
    {
        var response = ResponseFor(exception);

        response.Code = StatusFor(exception);
        response.Msg = MessageFor(exception);
        response.ErrorKind = ErrorKindFor(exception);

        // PR 2 (1.7.0): when the failure is a permission denial, enrich the
        // response with the missing permission name + the built-in roles that
        // grant it. Tentacle CLI and install-script consumers read these
        // structured fields and emit operator-actionable hints — without this,
        // every 403 is a bare "permission denied" that operators have to debug
        // by reading server source.
        if (exception is PermissionDeniedException permissionEx) EnrichForPermissionDenial(response, permissionEx);

        if (exception is ValidationException validationEx) response.FieldErrors = FieldErrorsOf(validationEx);
        else if (exception is RunbookValidationException runbookValidationEx && !string.IsNullOrWhiteSpace(runbookValidationEx.Field))
            response.FieldErrors = [new SquidFieldError(runbookValidationEx.Field, response.Msg)];
        else if (exception is PublicValuesNotConfirmedException { Values: { } unconfirmed })
            response.FieldErrors = unconfirmed.Select(v => new SquidFieldError($"{PublicValuesNotConfirmedException.Field}.{v.Name}", $"{v.Name} in {v.File} looks private")).ToList();
        else if (exception is PackageScriptsNotRunException scripts)
            response.FieldErrors = [new SquidFieldError(PackageScriptsNotRunException.Field, scripts.FileNames)];
        else if (exception is StepsChangedByHandException { Steps: not null } steps)
            response.FieldErrors = [new SquidFieldError(StepsChangedByHandException.Field, steps.Names), new SquidFieldError(StepsChangedByHandException.Sha256Field, steps.Steps.Sha256)];
        else if (exception is ReleaseWithoutSettingsException without)
            response.FieldErrors = [new SquidFieldError(without.Input, without.Missing)];

        return response;
    }

    public static int? RetryAfterSeconds(Exception exception) => exception switch
    {
        IdempotentRequestInFlightException => IdempotentRequestInFlightException.RetryAfterSeconds,
        PlanApplyInProgressException => PlanApplyInProgressException.RetryAfterSeconds,
        LiveStreamLimitReachedException => LiveStreamLimitReachedException.RetryAfterSeconds,
        MfaRateLimitedException rateLimited => rateLimited.RetryAfterSeconds,
        _ => null
    };

    public static HttpStatusCode StatusFor(Exception exception) => exception switch
    {
        ValidationException => HttpStatusCode.BadRequest,
        MfaChallengeInvalidException => HttpStatusCode.Unauthorized,
        MfaVerificationFailedException => HttpStatusCode.Unauthorized,
        RunbookNameConflictException => HttpStatusCode.Conflict,
        RunbookConflictException => HttpStatusCode.Conflict,
        RunbookValidationException => HttpStatusCode.BadRequest,
        RunbookEntityNotFoundException => HttpStatusCode.NotFound,
        ProcessContextMismatchException => HttpStatusCode.BadRequest,
        UnauthorizedAccessException => HttpStatusCode.Unauthorized,
        PermissionDeniedException => HttpStatusCode.Forbidden,
        ResourceNotFoundException => HttpStatusCode.NotFound,
        RoleAssignmentInAnotherSpaceException => HttpStatusCode.BadRequest,
        SystemRoleAssignmentToSpaceTeamException => HttpStatusCode.BadRequest,
        RoleScopeInAnotherSpaceException => HttpStatusCode.BadRequest,
        RoleNotForProjectsException => HttpStatusCode.BadRequest,
        MachineNotFoundException => HttpStatusCode.NotFound,
        PackageVersionFeedNotFoundException => HttpStatusCode.NotFound,
        PackageVersionTemplateException => HttpStatusCode.BadRequest,
        MachineNameConflictException => HttpStatusCode.Conflict,
        DeploymentAccountInUseException => HttpStatusCode.Conflict,
        ReleaseHasDeploymentsException => HttpStatusCode.Conflict,
        DeploymentAccountNotFoundException => HttpStatusCode.NotFound,
        CertificateInUseException => HttpStatusCode.Conflict,
        MachineEndpointUpdateNotApplicableException => HttpStatusCode.BadRequest,
        Squid.Core.Services.Security.Exceptions.EndpointSecretOriginChangedException => HttpStatusCode.BadRequest,
        OctopusImportSessionNotFoundException => HttpStatusCode.NotFound,
        OctopusImportSessionStateTransitionException => HttpStatusCode.Conflict,
        OctopusImportSessionConcurrencyException => HttpStatusCode.Conflict,
        OctopusImportSessionExpiredException => HttpStatusCode.Conflict,
        ImportedServerTaskReadOnlyException => HttpStatusCode.Conflict,
        RunbookTaskOperationNotSupportedException => HttpStatusCode.Conflict,
        VariableSetVersionConflictException => HttpStatusCode.Conflict,
        ProjectTriggerNotFoundException => HttpStatusCode.NotFound,
        ProjectTriggerRevisionConflictException => HttpStatusCode.Conflict,
        OctopusRestException => HttpStatusCode.BadRequest,
        OctopusImportSessionNotServerSourceException => HttpStatusCode.BadRequest,
        OctopusImportHistoryServerMismatchException => HttpStatusCode.BadRequest,
        OctopusImportApiKeyRestrictedException => HttpStatusCode.BadRequest,
        OctopusImportProjectSelectionInvalidException => HttpStatusCode.BadRequest,
        OctopusImportProjectSelectionBeyondReadException => HttpStatusCode.Conflict,
        OctopusImportHistoryStagingLostException => HttpStatusCode.Conflict,
        OctopusImportStorageException => HttpStatusCode.InsufficientStorage,
        PackageStoreNotFoundException => HttpStatusCode.NotFound,
        NoDefaultPackageStoreException => HttpStatusCode.NotFound,
        PackageStoreNameConflictException => HttpStatusCode.Conflict,
        DefaultPackageStoreDeletionException => HttpStatusCode.Conflict,
        PackageStoreConfigurationInvalidException => HttpStatusCode.BadRequest,
        PackageStoreProviderNotFoundException => HttpStatusCode.BadRequest,
        PackageStoreInUseException => HttpStatusCode.Conflict,
        PackageStoreLocationChangeException => HttpStatusCode.Conflict,
        BuiltInFeedNotFoundException => HttpStatusCode.NotFound,
        BuiltInPackageNotFoundException => HttpStatusCode.NotFound,
        PackageUploadTicketInvalidException => HttpStatusCode.Forbidden,
        PackageUploadTicketExpiredException => HttpStatusCode.Gone,
        PackageUploadTicketUsedException => HttpStatusCode.Conflict,
        TargetEnrollmentTicketInvalidException => HttpStatusCode.Forbidden,
        TargetEnrollmentTicketExpiredException => HttpStatusCode.Gone,
        TargetEnrollmentTicketUsedException => HttpStatusCode.Conflict,
        TargetEnrollmentOutsideTicketException => HttpStatusCode.Forbidden,
        TargetEnrollmentServerUrlMissingException => HttpStatusCode.BadRequest,
        TargetEnrollmentTicketRevokedException => HttpStatusCode.Forbidden,
        TargetEnrollmentTicketNotFoundException => HttpStatusCode.NotFound,
        PackageUploadSizeMismatchException => HttpStatusCode.BadRequest,
        PackageUploadDigestMismatchException => HttpStatusCode.BadRequest,
        PackageUploadDeclarationMissingException => HttpStatusCode.BadRequest,
        PackageUploadSignInRequiredException => HttpStatusCode.Unauthorized,
        PackageTooLargeException => HttpStatusCode.RequestEntityTooLarge,
        EmptyPackageUploadException => HttpStatusCode.BadRequest,
        UnsupportedPackageFormatException => HttpStatusCode.BadRequest,
        PackageArchiveRejectedException => HttpStatusCode.BadRequest,
        PackageIdRequiredException => HttpStatusCode.BadRequest,
        InvalidPackageIdException => HttpStatusCode.BadRequest,
        PackageVersionAlreadyExistsException => HttpStatusCode.Conflict,
        PackageVersionInUseException => HttpStatusCode.Conflict,
        PackageVersionBusyException => HttpStatusCode.Conflict,
        BuiltInPackageNoLongerStoredException => HttpStatusCode.Conflict,
        BuiltInFeedStoreInvalidException => HttpStatusCode.BadRequest,
        BuiltInPackageTooLargeToDeployException => HttpStatusCode.Conflict,
        BuiltInPackageIntegrityException => HttpStatusCode.InternalServerError,
        PackageArchiveLimitExceededException => HttpStatusCode.RequestEntityTooLarge,
        BuiltInFeedConflictException => HttpStatusCode.Conflict,
        BuiltInFeedDeletionException => HttpStatusCode.Conflict,
        BuiltInFeedTypeChangeException => HttpStatusCode.Conflict,
        BuiltInFeedCreationException => HttpStatusCode.Conflict,
        DeploymentValidationException => HttpStatusCode.BadRequest,
        RecipeInputInvalidException => HttpStatusCode.BadRequest,
        PublishFactsMissingException => HttpStatusCode.Conflict,
        PublishPackageReplacedException => HttpStatusCode.Conflict,
        PublicValuesNotConfirmedException => HttpStatusCode.Conflict,
        PublishRecipeUnknownException => HttpStatusCode.BadRequest,
        PublishNoRecipeFitsException => HttpStatusCode.BadRequest,
        PublishDefaultsMissingException => HttpStatusCode.BadRequest,
        PublishProjectNameConflictException => HttpStatusCode.Conflict,
        PublishTargetRolesConflictException => HttpStatusCode.Conflict,
        PackageScriptsNotRunException => HttpStatusCode.Conflict,
        StepsChangedByHandException => HttpStatusCode.Conflict,
        PublishRecipeTargetMismatchException => HttpStatusCode.Conflict,
        AppServerNotUsableException => HttpStatusCode.Conflict,
        AppServerChangeException => HttpStatusCode.Conflict,
        AppPublishedMeanwhileException => HttpStatusCode.Conflict,
        AppAlreadyExistsException => HttpStatusCode.Conflict,
        AppUploadRefusedException => HttpStatusCode.Conflict,
        AppVersionNotDeletableException => HttpStatusCode.Conflict,
        AppSetupInProgressException => HttpStatusCode.Conflict,
        AppSetupLimitReachedException => HttpStatusCode.Conflict,
        AppSetupFetchLimitReachedException => HttpStatusCode.Conflict,
        AppSourcePackageTakenException => HttpStatusCode.Conflict,
        AppSetupBusyException => HttpStatusCode.Conflict,
        PackageContentChangedException => HttpStatusCode.Conflict,
        PackageAdviceNotAvailableException => HttpStatusCode.Conflict,
        PackageAdviceProviderChangedException => HttpStatusCode.Conflict,
        PackageAdviceLimitReachedException => HttpStatusCode.Conflict,
        PackageStoreConcurrentChangeException => HttpStatusCode.Conflict,
        InvalidPackageBlobKeyException => HttpStatusCode.BadRequest,
        PackageBlobNotFoundException => HttpStatusCode.NotFound,
        UserAccountConcurrentChangeException => HttpStatusCode.Conflict,
        ApiKeyNotFoundException => HttpStatusCode.NotFound,
        ApiKeyOwnerNotFoundException => HttpStatusCode.NotFound,
        ApiKeyForAnotherPersonException => HttpStatusCode.Forbidden,
        ApiKeyForSystemUserException => HttpStatusCode.Forbidden,
        BootstrapApiKeyNotRevocableException => HttpStatusCode.Conflict,
        TargetTagNotFoundException => HttpStatusCode.NotFound,
        ReferencesOutsideSpaceException => HttpStatusCode.BadRequest,
        IdempotencyKeyInvalidException => HttpStatusCode.BadRequest,
        IdempotencyKeyReusedException => HttpStatusCode.UnprocessableEntity,
        IdempotentRequestInFlightException => HttpStatusCode.Conflict,
        HumanOnlyOperationException => HttpStatusCode.Forbidden,
        InteractiveSessionRequiredException => HttpStatusCode.Forbidden,
        AiAgentAccessDisabledException => HttpStatusCode.Forbidden,
        AiAgentWritesDisabledException => HttpStatusCode.Forbidden,
        NotAvailableToAiAgentsException => HttpStatusCode.Forbidden,
        AiAgentSpaceUnresolvedException => HttpStatusCode.Forbidden,
        AssistantWriteRefusedException => HttpStatusCode.Forbidden,
        PlanRequiredException => HttpStatusCode.PreconditionRequired,
        IdempotencyKeyRequiredException => HttpStatusCode.PreconditionRequired,
        PlanTokenInvalidException => HttpStatusCode.BadRequest,
        PlanExpiredException => HttpStatusCode.Conflict,
        PlanRequestMismatchException => HttpStatusCode.UnprocessableEntity,
        PlanDriftedException => HttpStatusCode.Conflict,
        PlanConfirmationRequiredException => HttpStatusCode.Conflict,
        PlanApplyInProgressException => HttpStatusCode.Conflict,
        PlanRejectedException => HttpStatusCode.Conflict,
        PlanApprovalNotFoundException => HttpStatusCode.NotFound,
        PlanApprovalExpiredException => HttpStatusCode.Gone,
        PlanApprovalAlreadyDecidedException => HttpStatusCode.Conflict,
        PlanOperationRejectedException => HttpStatusCode.BadRequest,
        McpRequestStateInvalidException => HttpStatusCode.BadRequest,
        OperationChangesStateException => HttpStatusCode.BadRequest,
        SecretSlotNotFoundException => HttpStatusCode.NotFound,
        SecretSlotClosedException => HttpStatusCode.Conflict,
        SecretRevealClosedException => HttpStatusCode.Conflict,
        RevealNeedsAPersonException => HttpStatusCode.Forbidden,
        SecretSlotLimitReachedException => HttpStatusCode.Conflict,
        SecretInPlainArgumentException => HttpStatusCode.BadRequest,
        AssistantModelFormatNotFoundException => HttpStatusCode.BadRequest,
        AssistantModelSettingsInvalidException => HttpStatusCode.BadRequest,
        AssistantModelKeyNeedsReentryException => HttpStatusCode.BadRequest,
        AssistantModelNotTestedException => HttpStatusCode.Conflict,
        AssistantModelSettingsConcurrentChangeException => HttpStatusCode.Conflict,
        AssistantConversationNotFoundException => HttpStatusCode.NotFound,
        AssistantRunNotFoundException => HttpStatusCode.NotFound,
        AssistantRunActiveException => HttpStatusCode.Conflict,
        AssistantTooManyRunsException => HttpStatusCode.TooManyRequests,
        AssistantNotEnabledException => HttpStatusCode.Conflict,
        AssistantSpaceDisabledException => HttpStatusCode.Forbidden,
        AssistantSpaceNotAccessibleException => HttpStatusCode.Forbidden,
        AssistantMessageInvalidException => HttpStatusCode.BadRequest,
        AssistantSpaceRequiredException => HttpStatusCode.BadRequest,
        RunnerPairingInvalidException => HttpStatusCode.Unauthorized,
        RunnerPairingRateLimitedException => HttpStatusCode.TooManyRequests,
        LiveStreamLimitReachedException => HttpStatusCode.TooManyRequests,
        RunnerRevokedException => HttpStatusCode.Unauthorized,
        RunnerTokenInvalidException => HttpStatusCode.Unauthorized,
        AssistantRunTokenInvalidException => HttpStatusCode.Unauthorized,
        RunnerTextTooLongException => HttpStatusCode.RequestEntityTooLarge,
        RunnerNotFoundException => HttpStatusCode.NotFound,
        RunnerLimitReachedException => HttpStatusCode.Conflict,
        AssistantLocalEnginesDisabledException => HttpStatusCode.Conflict,
        AssistantEngineInvalidException => HttpStatusCode.BadRequest,
        MfaChallengeExpiredException => HttpStatusCode.Gone,
        MfaChallengeLockedException => HttpStatusCode.TooManyRequests,
        MfaRateLimitedException => HttpStatusCode.TooManyRequests,
        MfaMasterKeyRequiredException => HttpStatusCode.Conflict,
        MfaNotEnrolledException => HttpStatusCode.Conflict,
        MfaAlreadyEnrolledException => HttpStatusCode.Conflict,
        MfaDisableForbiddenByPolicyException => HttpStatusCode.Conflict,
        MfaUnsupportedFactorException => HttpStatusCode.BadRequest,
        MfaNotSupportedForAccountException => HttpStatusCode.BadRequest,
        MfaSelfResetNotAllowedException => HttpStatusCode.Conflict,
        AuthenticationSettingsConcurrentChangeException => HttpStatusCode.Conflict,
        _ => HttpStatusCode.InternalServerError
    };

    private static string MessageFor(Exception exception) => exception switch
    {
        // Keep missing Runbook / Runbook Run responses indistinguishable from cross-space ResourceNotFoundException.
        RunbookEntityNotFoundException => ResourceNotFoundException.PublicMessage,
        // What the system said names a folder of the server; the log has it.
        UploadedFileNotKeptException or PackageBlobUnreadableException => exception.Message,
        _ => exception.InnerException != null ? $"{exception.Message} → {exception.InnerException.Message}" : exception.Message
    };

    private static string ErrorKindFor(Exception exception) => RunbookErrorKind(exception) ?? OctopusImportErrorKinds.Of(exception) ?? IdempotencyErrorKind(exception) ?? AgentGateErrorKind(exception) ?? PlanErrorKind(exception) ?? UploadTicketErrorKind(exception) ?? EnrollmentTicketErrorKind(exception) ?? AssistantErrorKind(exception) ?? LiveStreamErrorKind(exception) ?? PublishErrorKind(exception) ?? TwoFactorErrorKind(exception);

    private static string PublishErrorKind(Exception exception) => exception switch
    {
        PublicValuesNotConfirmedException => PublicValuesNotConfirmedException.ErrorKind,
        PackageScriptsNotRunException => PackageScriptsNotRunException.ErrorKind,
        StepsChangedByHandException => StepsChangedByHandException.ErrorKind,
        ReleaseWithoutSettingsException => ReleaseWithoutSettingsException.ErrorKind,
        _ => null
    };

    private static string RunbookErrorKind(Exception exception) => exception is RunbookValidationException validation ? validation.Code : null;

    // A plan waiting for a person's confirmation answers the plan's summary as data, for the AI agent to show before it sends the apply again.
    private static SquidResponse ResponseFor(Exception exception) => exception is PlanConfirmationRequiredException confirmation ? new SquidResponse<PlanConfirmationDto> { Data = confirmation.Confirmation } : new SquidResponse();

    private static string IdempotencyErrorKind(Exception exception) => exception switch
    {
        IdempotencyKeyInvalidException => IdempotencyKeyInvalidException.ErrorKind,
        IdempotencyKeyReusedException => IdempotencyKeyReusedException.ErrorKind,
        IdempotentRequestInFlightException => IdempotentRequestInFlightException.ErrorKind,
        _ => null
    };

    private static string AgentGateErrorKind(Exception exception) => exception switch
    {
        HumanOnlyOperationException => HumanOnlyOperationException.ErrorKind,
        InteractiveSessionRequiredException => InteractiveSessionRequiredException.ErrorKind,
        AiAgentAccessDisabledException => AiAgentAccessDisabledException.ErrorKind,
        AiAgentWritesDisabledException => AiAgentWritesDisabledException.ErrorKind,
        NotAvailableToAiAgentsException => NotAvailableToAiAgentsException.ErrorKind,
        AiAgentSpaceUnresolvedException => AiAgentSpaceUnresolvedException.ErrorKind,
        PlanRequiredException => PlanRequiredException.ErrorKind,
        IdempotencyKeyRequiredException => IdempotencyKeyRequiredException.ErrorKind,
        _ => null
    };

    private static string PlanErrorKind(Exception exception) => exception switch
    {
        PlanTokenInvalidException => PlanTokenInvalidException.ErrorKind,
        PlanExpiredException => PlanExpiredException.ErrorKind,
        PlanRequestMismatchException => PlanRequestMismatchException.ErrorKind,
        PlanDriftedException => PlanDriftedException.ErrorKind,
        PlanConfirmationRequiredException => PlanConfirmationRequiredException.ErrorKind,
        AssistantOperationNotAllowedException => AssistantOperationNotAllowedException.ErrorKind,
        AssistantProtectedEnvironmentException => AssistantProtectedEnvironmentException.ErrorKind,
        PlanApplyInProgressException => PlanApplyInProgressException.ErrorKind,
        PlanRejectedException => PlanRejectedException.ErrorKind,
        PlanApprovalNotFoundException => PlanApprovalNotFoundException.ErrorKind,
        PlanApprovalExpiredException => PlanApprovalExpiredException.ErrorKind,
        PlanApprovalAlreadyDecidedException => PlanApprovalAlreadyDecidedException.ErrorKind,
        PlanOperationRejectedException rejected => rejected.Issues?.FirstOrDefault()?.Code,
        McpRequestStateInvalidException => McpRequestStateInvalidException.ErrorKind,
        OperationChangesStateException => OperationChangesStateException.ErrorKind,
        SecretSlotClosedException => SecretSlotClosedException.ErrorKind,
        SecretRevealClosedException => SecretRevealClosedException.ErrorKind,
        RevealNeedsAPersonException => RevealNeedsAPersonException.ErrorKind,
        SecretSlotLimitReachedException => SecretSlotLimitReachedException.ErrorKind,
        SecretInPlainArgumentException => SecretInPlainArgumentException.ErrorKind,
        _ => null
    };

    private static string UploadTicketErrorKind(Exception exception) => exception switch
    {
        PackageUploadTicketInvalidException => PackageUploadTicketInvalidException.ErrorKind,
        PackageUploadTicketExpiredException => PackageUploadTicketExpiredException.ErrorKind,
        PackageUploadTicketUsedException => PackageUploadTicketUsedException.ErrorKind,
        PackageUploadSizeMismatchException => PackageUploadSizeMismatchException.ErrorKind,
        PackageUploadDigestMismatchException => PackageUploadDigestMismatchException.ErrorKind,
        PackageUploadDeclarationMissingException => PackageUploadDeclarationMissingException.ErrorKind,
        PackageUploadSignInRequiredException => PackageUploadSignInRequiredException.ErrorKind,
        _ => null
    };

    private static string EnrollmentTicketErrorKind(Exception exception) => exception switch
    {
        TargetEnrollmentTicketInvalidException => TargetEnrollmentTicketInvalidException.ErrorKind,
        TargetEnrollmentTicketExpiredException => TargetEnrollmentTicketExpiredException.ErrorKind,
        TargetEnrollmentTicketUsedException => TargetEnrollmentTicketUsedException.ErrorKind,
        TargetEnrollmentOutsideTicketException => TargetEnrollmentOutsideTicketException.ErrorKind,
        TargetEnrollmentServerUrlMissingException => TargetEnrollmentServerUrlMissingException.ErrorKind,
        TargetEnrollmentTicketRevokedException => TargetEnrollmentTicketRevokedException.ErrorKind,
        _ => null
    };

    private static string AssistantErrorKind(Exception exception) => exception switch
    {
        AssistantSpaceRequiredException => AssistantSpaceRequiredException.ErrorKind,
        AssistantRunActiveException => AssistantRunActiveException.ErrorKind,
        AssistantTooManyRunsException => AssistantTooManyRunsException.ErrorKind,
        AssistantMessageInvalidException => AssistantMessageInvalidException.ErrorKind,
        AssistantSpaceDisabledException => AssistantSpaceDisabledException.ErrorKind,
        AssistantSpaceNotAccessibleException => AssistantSpaceNotAccessibleException.ErrorKind,
        AssistantRunNotFoundException => AssistantRunNotFoundException.ErrorKind,
        AssistantConversationNotFoundException => AssistantConversationNotFoundException.ErrorKind,
        AssistantNotEnabledException => AssistantNotEnabledException.ErrorKind,
        AssistantModelNotTestedException => AssistantModelNotTestedException.ErrorKind,
        AssistantModelKeyNeedsReentryException => AssistantModelKeyNeedsReentryException.ErrorKind,
        AssistantModelSettingsInvalidException => AssistantModelSettingsInvalidException.ErrorKind,
        AssistantModelSettingsConcurrentChangeException => AssistantModelSettingsConcurrentChangeException.ErrorKind,
        AssistantModelFormatNotFoundException => AssistantModelFormatNotFoundException.ErrorKind,
        RunnerPairingInvalidException => RunnerPairingInvalidException.ErrorKind,
        RunnerPairingRateLimitedException => RunnerPairingRateLimitedException.ErrorKind,
        RunnerRevokedException => RunnerRevokedException.ErrorKind,
        RunnerTokenInvalidException => RunnerTokenInvalidException.ErrorKind,
        AssistantRunTokenInvalidException => AssistantRunTokenInvalidException.ErrorKind,
        RunnerTextTooLongException => RunnerTextTooLongException.ErrorKind,
        RunnerNotFoundException => RunnerNotFoundException.ErrorKind,
        RunnerLimitReachedException => RunnerLimitReachedException.ErrorKind,
        AssistantLocalEnginesDisabledException => AssistantLocalEnginesDisabledException.ErrorKind,
        AssistantEngineInvalidException => AssistantEngineInvalidException.ErrorKind,
        _ => null
    };

    private static string LiveStreamErrorKind(Exception exception) => exception is LiveStreamLimitReachedException ? LiveStreamLimitReachedException.ErrorKind : null;

    private static string TwoFactorErrorKind(Exception exception) => exception switch
    {
        MfaChallengeInvalidException => MfaChallengeInvalidException.ErrorKind,
        MfaChallengeExpiredException => MfaChallengeExpiredException.ErrorKind,
        MfaChallengeLockedException => MfaChallengeLockedException.ErrorKind,
        MfaVerificationFailedException => MfaVerificationFailedException.ErrorKind,
        MfaRateLimitedException => MfaRateLimitedException.ErrorKind,
        MfaMasterKeyRequiredException => MfaMasterKeyRequiredException.ErrorKind,
        MfaNotEnrolledException => MfaNotEnrolledException.ErrorKind,
        MfaAlreadyEnrolledException => MfaAlreadyEnrolledException.ErrorKind,
        MfaDisableForbiddenByPolicyException => MfaDisableForbiddenByPolicyException.ErrorKind,
        MfaUnsupportedFactorException => MfaUnsupportedFactorException.ErrorKind,
        MfaNotSupportedForAccountException => MfaNotSupportedForAccountException.ErrorKind,
        MfaSelfResetNotAllowedException => MfaSelfResetNotAllowedException.ErrorKind,
        AuthenticationSettingsConcurrentChangeException => AuthenticationSettingsConcurrentChangeException.ErrorKind,
        _ => null
    };

    private static List<SquidFieldError> FieldErrorsOf(ValidationException exception) => exception.Errors.Select(e => new SquidFieldError(e.PropertyName, e.ErrorMessage)).ToList();

    private static void EnrichForPermissionDenial(SquidResponse response, PermissionDeniedException ex)
    {
        var permissionName = ex.Permission.ToString();
        var suggestedRoles = PermissionRoleResolver.GetBuiltInRolesGranting(ex.Permission);
        var hint = PermissionRoleResolver.BuildOperatorHint(ex.Permission);

        response.MissingPermission = permissionName;
        response.SuggestedRoles = suggestedRoles;
        response.Msg = $"{response.Msg} {hint}";
    }
}
