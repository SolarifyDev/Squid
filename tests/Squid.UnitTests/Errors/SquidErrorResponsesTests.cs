using Squid.Message.Models.Publishing;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Squid.Api.Errors;
using Squid.Api.Filters;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Middlewares.DryRun;
using Squid.Core.Services.Account.ApiKeys.Exceptions;
using Squid.Core.Services.Account.Exceptions;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Assistant.Conversations.Exceptions;
using Squid.Core.Services.Assistant.Settings.Exceptions;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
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
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Core.Services.TargetTags.Exceptions;
using Squid.Message.Enums;
using Squid.Message.Models.Plans;
using Squid.Message.Response;

namespace Squid.UnitTests.Errors;

/// <summary>
/// The shared exception → envelope mapping. REST (<see cref="GlobalExceptionFilter"/>) and every other entry point answer failures through
/// <see cref="SquidErrorResponses.From"/>; these tests pin the mapping and prove the filter adds nothing to it on legacy routes, so a second
/// surface built on the mapper answers byte-for-byte what REST answers.
/// </summary>
public class SquidErrorResponsesTests
{
    public static TheoryData<Type, HttpStatusCode> MappedStatuses => new()
    {
        { typeof(ValidationException), HttpStatusCode.BadRequest },
        { typeof(RunbookNameConflictException), HttpStatusCode.Conflict },
        { typeof(RunbookConflictException), HttpStatusCode.Conflict },
        { typeof(RunbookValidationException), HttpStatusCode.BadRequest },
        { typeof(RunbookEntityNotFoundException), HttpStatusCode.NotFound },
        { typeof(ProcessContextMismatchException), HttpStatusCode.BadRequest },
        { typeof(UnauthorizedAccessException), HttpStatusCode.Unauthorized },
        { typeof(PermissionDeniedException), HttpStatusCode.Forbidden },
        { typeof(ResourceNotFoundException), HttpStatusCode.NotFound },
        { typeof(RoleAssignmentInAnotherSpaceException), HttpStatusCode.BadRequest },
        { typeof(SystemRoleAssignmentToSpaceTeamException), HttpStatusCode.BadRequest },
        { typeof(RoleScopeInAnotherSpaceException), HttpStatusCode.BadRequest },
        { typeof(RoleNotForProjectsException), HttpStatusCode.BadRequest },
        { typeof(MachineNotFoundException), HttpStatusCode.NotFound },
        { typeof(PackageVersionFeedNotFoundException), HttpStatusCode.NotFound },
        { typeof(PackageVersionTemplateException), HttpStatusCode.BadRequest },
        { typeof(MachineNameConflictException), HttpStatusCode.Conflict },
        { typeof(DeploymentAccountInUseException), HttpStatusCode.Conflict },
        { typeof(DeploymentAccountNotFoundException), HttpStatusCode.NotFound },
        { typeof(CertificateInUseException), HttpStatusCode.Conflict },
        { typeof(MachineEndpointUpdateNotApplicableException), HttpStatusCode.BadRequest },
        { typeof(Squid.Core.Services.Security.Exceptions.EndpointSecretOriginChangedException), HttpStatusCode.BadRequest },
        { typeof(OctopusImportSessionNotFoundException), HttpStatusCode.NotFound },
        { typeof(OctopusImportSessionStateTransitionException), HttpStatusCode.Conflict },
        { typeof(OctopusImportSessionConcurrencyException), HttpStatusCode.Conflict },
        { typeof(OctopusImportSessionExpiredException), HttpStatusCode.Conflict },
        { typeof(ImportedServerTaskReadOnlyException), HttpStatusCode.Conflict },
        { typeof(RunbookTaskOperationNotSupportedException), HttpStatusCode.Conflict },
        { typeof(VariableSetVersionConflictException), HttpStatusCode.Conflict },
        { typeof(ProjectTriggerNotFoundException), HttpStatusCode.NotFound },
        { typeof(ProjectTriggerRevisionConflictException), HttpStatusCode.Conflict },
        { typeof(OctopusRestException), HttpStatusCode.BadRequest },
        { typeof(OctopusImportSessionNotServerSourceException), HttpStatusCode.BadRequest },
        { typeof(OctopusImportHistoryServerMismatchException), HttpStatusCode.BadRequest },
        { typeof(OctopusImportApiKeyRestrictedException), HttpStatusCode.BadRequest },
        { typeof(OctopusImportProjectSelectionInvalidException), HttpStatusCode.BadRequest },
        { typeof(OctopusImportProjectSelectionBeyondReadException), HttpStatusCode.Conflict },
        { typeof(OctopusImportHistoryStagingLostException), HttpStatusCode.Conflict },
        { typeof(OctopusImportStorageException), HttpStatusCode.InsufficientStorage },
        { typeof(PackageStoreNotFoundException), HttpStatusCode.NotFound },
        { typeof(AssistantModelFormatNotFoundException), HttpStatusCode.BadRequest },
        { typeof(AssistantModelSettingsInvalidException), HttpStatusCode.BadRequest },
        { typeof(AssistantModelKeyNeedsReentryException), HttpStatusCode.BadRequest },
        { typeof(AssistantModelNotTestedException), HttpStatusCode.Conflict },
        { typeof(AssistantModelSettingsConcurrentChangeException), HttpStatusCode.Conflict },
        { typeof(AssistantConversationNotFoundException), HttpStatusCode.NotFound },
        { typeof(AssistantRunNotFoundException), HttpStatusCode.NotFound },
        { typeof(AssistantRunActiveException), HttpStatusCode.Conflict },
        { typeof(AssistantNotEnabledException), HttpStatusCode.Conflict },
        { typeof(AssistantSpaceDisabledException), HttpStatusCode.Forbidden },
        { typeof(AssistantSpaceNotAccessibleException), HttpStatusCode.Forbidden },
        { typeof(AssistantMessageInvalidException), HttpStatusCode.BadRequest },
        { typeof(AssistantSpaceRequiredException), HttpStatusCode.BadRequest },
        { typeof(NoDefaultPackageStoreException), HttpStatusCode.NotFound },
        { typeof(PackageStoreNameConflictException), HttpStatusCode.Conflict },
        { typeof(DefaultPackageStoreDeletionException), HttpStatusCode.Conflict },
        { typeof(PackageStoreConfigurationInvalidException), HttpStatusCode.BadRequest },
        { typeof(PackageStoreProviderNotFoundException), HttpStatusCode.BadRequest },
        { typeof(PackageStoreInUseException), HttpStatusCode.Conflict },
        { typeof(PackageStoreLocationChangeException), HttpStatusCode.Conflict },
        { typeof(BuiltInFeedNotFoundException), HttpStatusCode.NotFound },
        { typeof(BuiltInPackageNotFoundException), HttpStatusCode.NotFound },
        { typeof(PackageTooLargeException), HttpStatusCode.RequestEntityTooLarge },
        { typeof(EmptyPackageUploadException), HttpStatusCode.BadRequest },
        { typeof(UnsupportedPackageFormatException), HttpStatusCode.BadRequest },
        { typeof(PackageArchiveRejectedException), HttpStatusCode.BadRequest },
        { typeof(PackageIdRequiredException), HttpStatusCode.BadRequest },
        { typeof(InvalidPackageIdException), HttpStatusCode.BadRequest },
        { typeof(PackageVersionAlreadyExistsException), HttpStatusCode.Conflict },
        { typeof(PackageVersionInUseException), HttpStatusCode.Conflict },
        { typeof(PackageVersionBusyException), HttpStatusCode.Conflict },
        { typeof(BuiltInPackageNoLongerStoredException), HttpStatusCode.Conflict },
        { typeof(BuiltInFeedStoreInvalidException), HttpStatusCode.BadRequest },
        { typeof(BuiltInPackageTooLargeToDeployException), HttpStatusCode.Conflict },
        { typeof(BuiltInPackageIntegrityException), HttpStatusCode.InternalServerError },
        { typeof(PackageArchiveLimitExceededException), HttpStatusCode.RequestEntityTooLarge },
        { typeof(BuiltInFeedConflictException), HttpStatusCode.Conflict },
        { typeof(BuiltInFeedDeletionException), HttpStatusCode.Conflict },
        { typeof(BuiltInFeedTypeChangeException), HttpStatusCode.Conflict },
        { typeof(BuiltInFeedCreationException), HttpStatusCode.Conflict },
        { typeof(DeploymentValidationException), HttpStatusCode.BadRequest },
        { typeof(RecipeInputInvalidException), HttpStatusCode.BadRequest },
        { typeof(PublishFactsMissingException), HttpStatusCode.Conflict },
        { typeof(PublishPackageReplacedException), HttpStatusCode.Conflict },
        { typeof(PublicValuesNotConfirmedException), HttpStatusCode.Conflict },
        { typeof(PublishRecipeUnknownException), HttpStatusCode.BadRequest },
        { typeof(PublishNoRecipeFitsException), HttpStatusCode.BadRequest },
        { typeof(PublishDefaultsMissingException), HttpStatusCode.BadRequest },
        { typeof(PublishProjectNameConflictException), HttpStatusCode.Conflict },
        { typeof(PublishTargetRolesConflictException), HttpStatusCode.Conflict },
        { typeof(PackageScriptsNotRunException), HttpStatusCode.Conflict },
        { typeof(StepsChangedByHandException), HttpStatusCode.Conflict },
        { typeof(ReleaseWithoutSettingsException), HttpStatusCode.BadRequest },
        { typeof(PublishRecipeTargetMismatchException), HttpStatusCode.Conflict },
        { typeof(AppServerNotUsableException), HttpStatusCode.Conflict },
        { typeof(AppServerChangeException), HttpStatusCode.Conflict },
        { typeof(AppPublishedMeanwhileException), HttpStatusCode.Conflict },
        { typeof(AppAlreadyExistsException), HttpStatusCode.Conflict },
        { typeof(AppUploadRefusedException), HttpStatusCode.Conflict },
        { typeof(AppVersionNotDeletableException), HttpStatusCode.Conflict },
        { typeof(PackageStoreConcurrentChangeException), HttpStatusCode.Conflict },
        { typeof(InvalidPackageBlobKeyException), HttpStatusCode.BadRequest },
        { typeof(PackageBlobNotFoundException), HttpStatusCode.NotFound },
        { typeof(UserAccountConcurrentChangeException), HttpStatusCode.Conflict },
        { typeof(ApiKeyNotFoundException), HttpStatusCode.NotFound },
        { typeof(ApiKeyOwnerNotFoundException), HttpStatusCode.NotFound },
        { typeof(ApiKeyForAnotherPersonException), HttpStatusCode.Forbidden },
        { typeof(ApiKeyForSystemUserException), HttpStatusCode.Forbidden },
        { typeof(BootstrapApiKeyNotRevocableException), HttpStatusCode.Conflict },
        { typeof(TargetTagNotFoundException), HttpStatusCode.NotFound },
        { typeof(ReferencesOutsideSpaceException), HttpStatusCode.BadRequest },
        { typeof(IdempotencyKeyInvalidException), HttpStatusCode.BadRequest },
        { typeof(IdempotencyKeyReusedException), HttpStatusCode.UnprocessableEntity },
        { typeof(IdempotentRequestInFlightException), HttpStatusCode.Conflict },
        { typeof(HumanOnlyOperationException), HttpStatusCode.Forbidden },
        { typeof(InteractiveSessionRequiredException), HttpStatusCode.Forbidden },
        { typeof(AiAgentAccessDisabledException), HttpStatusCode.Forbidden },
        { typeof(AiAgentWritesDisabledException), HttpStatusCode.Forbidden },
        { typeof(NotAvailableToAiAgentsException), HttpStatusCode.Forbidden },
        { typeof(AiAgentSpaceUnresolvedException), HttpStatusCode.Forbidden },
        { typeof(PlanRequiredException), HttpStatusCode.PreconditionRequired },
        { typeof(IdempotencyKeyRequiredException), HttpStatusCode.PreconditionRequired },
        { typeof(PlanTokenInvalidException), HttpStatusCode.BadRequest },
        { typeof(PlanExpiredException), HttpStatusCode.Conflict },
        { typeof(PlanRequestMismatchException), HttpStatusCode.UnprocessableEntity },
        { typeof(PlanDriftedException), HttpStatusCode.Conflict },
        { typeof(PlanConfirmationRequiredException), HttpStatusCode.Conflict },
        { typeof(PlanApplyInProgressException), HttpStatusCode.Conflict },
        { typeof(PlanRejectedException), HttpStatusCode.Conflict },
        { typeof(PlanApprovalNotFoundException), HttpStatusCode.NotFound },
        { typeof(PlanApprovalExpiredException), HttpStatusCode.Gone },
        { typeof(PlanApprovalAlreadyDecidedException), HttpStatusCode.Conflict },
        { typeof(PlanOperationRejectedException), HttpStatusCode.BadRequest },
        { typeof(Squid.Api.Mcp.Exceptions.OperationChangesStateException), HttpStatusCode.BadRequest },
        { typeof(McpRequestStateInvalidException), HttpStatusCode.BadRequest },
        { typeof(ReleaseHasDeploymentsException), HttpStatusCode.Conflict },
        { typeof(PackageUploadTicketInvalidException), HttpStatusCode.Forbidden },
        { typeof(PackageUploadTicketExpiredException), HttpStatusCode.Gone },
        { typeof(PackageUploadTicketUsedException), HttpStatusCode.Conflict },
        { typeof(PackageUploadSizeMismatchException), HttpStatusCode.BadRequest },
        { typeof(PackageUploadDigestMismatchException), HttpStatusCode.BadRequest },
        { typeof(PackageUploadDeclarationMissingException), HttpStatusCode.BadRequest },
        { typeof(PackageUploadSignInRequiredException), HttpStatusCode.Unauthorized },
        { typeof(Squid.Core.Services.Machines.Exceptions.TargetEnrollmentTicketInvalidException), HttpStatusCode.Forbidden },
        { typeof(Squid.Core.Services.Machines.Exceptions.TargetEnrollmentTicketExpiredException), HttpStatusCode.Gone },
        { typeof(Squid.Core.Services.Machines.Exceptions.TargetEnrollmentTicketUsedException), HttpStatusCode.Conflict },
        { typeof(Squid.Core.Services.Machines.Exceptions.TargetEnrollmentOutsideTicketException), HttpStatusCode.Forbidden },
        { typeof(Squid.Core.Services.Machines.Exceptions.TargetEnrollmentServerUrlMissingException), HttpStatusCode.BadRequest },
        { typeof(Squid.Core.Services.Machines.Exceptions.TargetEnrollmentTicketRevokedException), HttpStatusCode.Forbidden },
        { typeof(Squid.Core.Services.Machines.Exceptions.TargetEnrollmentTicketNotFoundException), HttpStatusCode.NotFound },
        { typeof(Squid.Core.Services.Secrets.Exceptions.SecretSlotNotFoundException), HttpStatusCode.NotFound },
        { typeof(Squid.Core.Services.Apps.Exceptions.AppSetupInProgressException), HttpStatusCode.Conflict },
        { typeof(Squid.Core.Services.Apps.Exceptions.AppSetupLimitReachedException), HttpStatusCode.Conflict },
        { typeof(Squid.Core.Services.Apps.Exceptions.AppSetupFetchLimitReachedException), HttpStatusCode.Conflict },
        { typeof(Squid.Core.Services.Apps.Exceptions.AppSourcePackageTakenException), HttpStatusCode.Conflict },
        { typeof(Squid.Core.Services.Apps.Exceptions.AppSetupBusyException), HttpStatusCode.Conflict },
        { typeof(Squid.Core.Services.Publishing.Advice.Exceptions.PackageAdviceNotAvailableException), HttpStatusCode.Conflict },
        { typeof(Squid.Core.Services.Publishing.Advice.Exceptions.PackageAdviceProviderChangedException), HttpStatusCode.Conflict },
        { typeof(Squid.Core.Services.Publishing.Advice.Exceptions.PackageAdviceLimitReachedException), HttpStatusCode.Conflict },
        { typeof(Squid.Core.Services.Packages.Reading.Exceptions.PackageContentChangedException), HttpStatusCode.Conflict },
        { typeof(Squid.Core.Services.Secrets.Exceptions.SecretSlotClosedException), HttpStatusCode.Conflict },
        { typeof(Squid.Core.Services.Secrets.Exceptions.SecretRevealClosedException), HttpStatusCode.Conflict },
        { typeof(Squid.Core.Services.Secrets.Exceptions.RevealNeedsAPersonException), HttpStatusCode.Forbidden },
        { typeof(Squid.Core.Services.Secrets.Exceptions.SecretSlotLimitReachedException), HttpStatusCode.Conflict },
        { typeof(Squid.Api.Mcp.Exceptions.SecretInPlainArgumentException), HttpStatusCode.BadRequest },
        { typeof(Squid.Core.Services.Assistant.Conversations.Exceptions.AssistantTooManyRunsException), HttpStatusCode.TooManyRequests },
        { typeof(Squid.Core.Services.Assistant.Writes.Exceptions.AssistantOperationNotAllowedException), HttpStatusCode.Forbidden },
        { typeof(Squid.Core.Services.Assistant.Writes.Exceptions.AssistantProtectedEnvironmentException), HttpStatusCode.Forbidden },
        { typeof(Squid.Core.Services.Assistant.Runners.Exceptions.RunnerPairingInvalidException), HttpStatusCode.Unauthorized },
        { typeof(Squid.Core.Services.Assistant.Runners.Exceptions.RunnerPairingRateLimitedException), HttpStatusCode.TooManyRequests },
        { typeof(Squid.Core.Services.Assistant.Runners.Exceptions.RunnerRevokedException), HttpStatusCode.Unauthorized },
        { typeof(Squid.Core.Services.Assistant.Runners.Exceptions.RunnerTokenInvalidException), HttpStatusCode.Unauthorized },
        { typeof(Squid.Core.Services.Assistant.Runners.Exceptions.AssistantRunTokenInvalidException), HttpStatusCode.Unauthorized },
        { typeof(Squid.Core.Services.Assistant.Runners.Exceptions.RunnerTextTooLongException), HttpStatusCode.RequestEntityTooLarge },
        { typeof(Squid.Core.Services.Assistant.Runners.Exceptions.RunnerNotFoundException), HttpStatusCode.NotFound },
        { typeof(Squid.Core.Services.Assistant.Runners.Exceptions.RunnerLimitReachedException), HttpStatusCode.Conflict },
        { typeof(Squid.Core.Services.Assistant.Runners.Exceptions.AssistantLocalEnginesDisabledException), HttpStatusCode.Conflict },
        { typeof(Squid.Core.Services.Assistant.Runners.Exceptions.AssistantEngineInvalidException), HttpStatusCode.BadRequest },
        { typeof(MfaChallengeInvalidException), HttpStatusCode.Unauthorized },
        { typeof(MfaChallengeExpiredException), HttpStatusCode.Gone },
        { typeof(MfaChallengeLockedException), HttpStatusCode.TooManyRequests },
        { typeof(MfaVerificationFailedException), HttpStatusCode.Unauthorized },
        { typeof(MfaRateLimitedException), HttpStatusCode.TooManyRequests },
        { typeof(MfaMasterKeyRequiredException), HttpStatusCode.Conflict },
        { typeof(MfaNotEnrolledException), HttpStatusCode.Conflict },
        { typeof(MfaAlreadyEnrolledException), HttpStatusCode.Conflict },
        { typeof(MfaDisableForbiddenByPolicyException), HttpStatusCode.Conflict },
        { typeof(MfaUnsupportedFactorException), HttpStatusCode.BadRequest },
        { typeof(MfaNotSupportedForAccountException), HttpStatusCode.BadRequest },
        { typeof(MfaSelfResetNotAllowedException), HttpStatusCode.Conflict },
        { typeof(AuthenticationSettingsConcurrentChangeException), HttpStatusCode.Conflict },
    };

    [Fact]
    public void ValuesNobodyConfirmed_AreNamedOneByOne()
    {
        var answer = SquidErrorResponses.From(new PublicValuesNotConfirmedException([new Squid.Message.Models.Publishing.BuildPublicValue { Name = "VITE_A", File = ".env" }, new Squid.Message.Models.Publishing.BuildPublicValue { Name = "VITE_B", File = ".env.local" }], PublicValuesNotConfirmedException.ByName));

        answer.ErrorKind.ShouldBe("public_values_not_confirmed");
        answer.FieldErrors.Select(e => e.Field).ShouldBe(["confirmedPublicNames.VITE_A", "confirmedPublicNames.VITE_B"]);
        answer.FieldErrors[1].Message.ShouldContain(".env.local");
    }

    [Theory]
    [MemberData(nameof(MappedStatuses))]
    public void From_MapsEachKnownException_ToItsStatus(Type exceptionType, HttpStatusCode expected)
    {
        SquidErrorResponses.From(Instance(exceptionType)).Code.ShouldBe(expected);
    }

    public static IEnumerable<object[]> UnmappedExceptionTypes() => AllExceptionTypes().Where(t => !MappedTypes().Any(m => m.IsAssignableFrom(t))).Select(t => new object[] { t });

    [Theory]
    [MemberData(nameof(UnmappedExceptionTypes))]
    public void From_AnyOtherException_Is500(Type exceptionType)
    {
        SquidErrorResponses.From(Instance(exceptionType)).Code.ShouldBe(HttpStatusCode.InternalServerError);
    }

    public static IEnumerable<object[]> EveryExceptionType() => AllExceptionTypes().Select(t => new object[] { t });

    // Drift guard: on a legacy route the filter answers exactly the shared envelope (same type, same JSON) and adds only the Retry-After it names.
    [Theory]
    [MemberData(nameof(EveryExceptionType))]
    public void Filter_AnswersTheSharedEnvelope_ForEveryExceptionType(Type exceptionType)
    {
        var exception = Instance(exceptionType);

        var shared = SquidErrorResponses.From(exception);
        var (filtered, retryAfter) = Filter(exception);

        filtered.GetType().ShouldBe(shared.GetType());
        Json(filtered).ShouldBe(Json(shared));
        retryAfter.ShouldBe(SquidErrorResponses.RetryAfterSeconds(exception)?.ToString());
    }

    [Fact]
    public void Filter_AnswersTheSharedEnvelope_ForAValidationFailure()
    {
        var exception = new ValidationException(new[] { new ValidationFailure("ClusterUrl", "Enter the URL.") });

        Json(Filter(exception).Response).ShouldBe(Json(SquidErrorResponses.From(exception)));
    }

    [Theory]
    [InlineData(typeof(IdempotentRequestInFlightException), 1)]
    [InlineData(typeof(PlanApplyInProgressException), 5)]
    [InlineData(typeof(PlanDriftedException), null)]
    [InlineData(typeof(InvalidOperationException), null)]
    public void RetryAfterSeconds_OnlyForRequestsWorthRetrying(Type exceptionType, int? expected)
    {
        SquidErrorResponses.RetryAfterSeconds(Instance(exceptionType)).ShouldBe(expected);
    }

    [Fact]
    public void From_JoinsTheInnerExceptionMessage()
    {
        SquidErrorResponses.From(new InvalidOperationException("outer", new Exception("inner"))).Msg.ShouldBe("outer → inner");
    }

    // 401 means that the caller has to sign in, and the page signs them out for it. That Squid may not use a folder is a fault of the server, and where the folder is stays in the log.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void From_AFolderSquidMayNotUse_IsAFaultOfTheServer_AndNamesNoFolder(bool isWrite)
    {
        var denied = new UnauthorizedAccessException("Access to the path '/secret-folder' is denied.");
        Exception exception = isWrite ? new UploadedFileNotKeptException(denied) : new PackageBlobUnreadableException("a/b.zip", denied);

        foreach (var response in new[] { SquidErrorResponses.From(exception), CanonicalErrorRule.From(exception) }) response.Code.ShouldBe(HttpStatusCode.InternalServerError);

        SquidErrorResponses.From(exception).Msg.ShouldBe(exception.Message);
        exception.Message.ShouldNotContain("secret-folder");
    }

    [Fact]
    public void From_ValidationFailure_ListsEachFieldError()
    {
        var exception = new ValidationException(new[] { new ValidationFailure("ProviderConfig.ClusterName", "Enter the EKS cluster name."), new ValidationFailure("ClusterUrl", "Enter the URL.") });

        SquidErrorResponses.From(exception).FieldErrors.ShouldBe(new[] { new SquidFieldError("ProviderConfig.ClusterName", "Enter the EKS cluster name."), new SquidFieldError("ClusterUrl", "Enter the URL.") });
    }

    [Fact]
    public void From_RunbookValidationAndNameConflict_PopulatesErrorKindAndFieldErrors()
    {
        var validation = new RunbookValidationException("runbook.environment_not_allowed", "EnvironmentId", "Environment not allowed.");
        var validationResponse = SquidErrorResponses.From(validation);
        validationResponse.Code.ShouldBe(HttpStatusCode.BadRequest);
        validationResponse.ErrorKind.ShouldBe("runbook.environment_not_allowed");
        validationResponse.FieldErrors.ShouldBe([new SquidFieldError("EnvironmentId", "Environment not allowed.")]);

        var conflict = new RunbookNameConflictException("Recovery");
        var conflictResponse = SquidErrorResponses.From(conflict);
        conflictResponse.Code.ShouldBe(HttpStatusCode.Conflict);
        conflictResponse.ErrorKind.ShouldBe("runbook.name_conflict");
        conflictResponse.FieldErrors.ShouldBe([new SquidFieldError("Name", conflict.Message)]);
    }

    [Fact]
    public void From_RunbookEntityNotFound_MatchesResourceNotFoundEnvelopeToPreventCrossSpaceOracle()
    {
        var missingRun = SquidErrorResponses.From(new RunbookEntityNotFoundException("Runbook Run", 999999));
        var missingRunbook = SquidErrorResponses.From(new RunbookEntityNotFoundException("Runbook", 42));
        var crossSpace = SquidErrorResponses.From(new ResourceInUngrantedSpaceException(resourceSpaceId: 2, namedSpaceId: 1));

        missingRun.Code.ShouldBe(HttpStatusCode.NotFound);
        missingRun.Msg.ShouldBe(ResourceNotFoundException.PublicMessage);
        Json(missingRun).ShouldBe(Json(crossSpace));
        Json(missingRunbook).ShouldBe(Json(crossSpace));
    }

    [Fact]
    public void From_PermissionDenied_NamesThePermission_AndTheRolesThatGrantIt()
    {
        var response = SquidErrorResponses.From(new PermissionDeniedException(Permission.ProjectView, "denied"));

        response.MissingPermission.ShouldBe("ProjectView");
        response.SuggestedRoles.ShouldContain("Project Viewer");
        response.Msg.ShouldEndWith("add 'ProjectView' to their existing role.");
    }

    [Fact]
    public void From_ConfirmationRequired_CarriesThePlanSummaryAsData()
    {
        var confirmation = new PlanConfirmationDto { PlanId = "plan-1", Risk = ChangeRisk.High };

        var response = SquidErrorResponses.From(new PlanConfirmationRequiredException(confirmation)).ShouldBeOfType<SquidResponse<PlanConfirmationDto>>();

        response.ErrorKind.ShouldBe("ConfirmationRequired");
        response.Data.ShouldBeSameAs(confirmation);
    }

    [Theory]
    [InlineData(typeof(IdempotencyKeyReusedException), "IdempotencyKeyReused")]
    [InlineData(typeof(HumanOnlyOperationException), "HumanOnlyOperation")]
    [InlineData(typeof(PlanDriftedException), "PlanDrifted")]
    [InlineData(typeof(PackageUploadTicketInvalidException), "UploadTicketInvalid")]
    [InlineData(typeof(PackageUploadTicketExpiredException), "UploadTicketExpired")]
    [InlineData(typeof(PackageUploadTicketUsedException), "UploadTicketUsed")]
    [InlineData(typeof(PackageUploadSizeMismatchException), "UploadSizeMismatch")]
    [InlineData(typeof(PackageUploadDigestMismatchException), "UploadDigestMismatch")]
    [InlineData(typeof(PackageUploadDeclarationMissingException), "UploadDeclarationMissing")]
    [InlineData(typeof(PackageUploadSignInRequiredException), "UploadSignInRequired")]
    [InlineData(typeof(Squid.Core.Services.Machines.Exceptions.TargetEnrollmentTicketInvalidException), "EnrollmentTicketInvalid")]
    [InlineData(typeof(Squid.Core.Services.Machines.Exceptions.TargetEnrollmentTicketExpiredException), "EnrollmentTicketExpired")]
    [InlineData(typeof(Squid.Core.Services.Machines.Exceptions.TargetEnrollmentTicketUsedException), "EnrollmentTicketUsed")]
    [InlineData(typeof(Squid.Core.Services.Machines.Exceptions.TargetEnrollmentOutsideTicketException), "EnrollmentOutsideTicket")]
    [InlineData(typeof(Squid.Core.Services.Machines.Exceptions.TargetEnrollmentServerUrlMissingException), "EnrollmentServerUrlMissing")]
    [InlineData(typeof(Squid.Core.Services.Machines.Exceptions.TargetEnrollmentTicketRevokedException), "EnrollmentTicketRevoked")]
    [InlineData(typeof(InvalidOperationException), null)]
    public void From_CarriesTheErrorKind(Type exceptionType, string expected)
    {
        SquidErrorResponses.From(Instance(exceptionType)).ErrorKind.ShouldBe(expected);
    }

    private static IEnumerable<Type> MappedTypes() => MappedStatuses.Select(row => (Type)row[0]);

    private static IEnumerable<Type> AllExceptionTypes() => typeof(DryRunHaltException).Assembly.GetTypes().Concat(typeof(SquidResponse).Assembly.GetTypes()).Where(IsConcreteException).Concat([typeof(UnauthorizedAccessException), typeof(InvalidOperationException)]).OrderBy(t => t.FullName);

    private static bool IsConcreteException(Type type) => typeof(Exception).IsAssignableFrom(type) && !type.IsAbstract && !type.ContainsGenericParameters;

    // Built without running a constructor, so every exception type gets an instance; an abstract type stands in through a concrete subclass.
    // A validation failure is built for real: the mapper reads its list of errors.
    [Fact]
    public void From_PackageScriptsNotRun_NamesTheFilesUnderTheFieldThatAgrees()
    {
        var response = SquidErrorResponses.From(new PackageScriptsNotRunException(["PreDeploy.sh", "PostDeploy.ps1"]));

        response.ErrorKind.ShouldBe("package_scripts_not_run");
        response.FieldErrors.ShouldHaveSingleItem().ShouldSatisfyAllConditions(f => f.Field.ShouldBe("withoutPackageScripts"), f => f.Message.ShouldBe("PreDeploy.sh, PostDeploy.ps1"));
    }

    [Fact]
    public void From_StepsChangedByHand_NamesTheStepsAndWhatTheyAreNow()
    {
        var response = SquidErrorResponses.From(new StepsChangedByHandException(new ChangedSteps { Names = ["Deploy package", "Build and run"], Sha256 = "ab12", Question = StepsQuestion.KeepOrReplace }));

        response.ErrorKind.ShouldBe("steps_changed_by_hand");
        response.FieldErrors.Select(f => (f.Field, f.Message)).ShouldBe([("steps", "Deploy package, Build and run"), ("stepsSha256", "ab12")]);
    }

    // Whoever read the refusal before it had a kind finds the same status, field and words.
    [Fact]
    public void From_ReleaseWithoutSettings_SaysWhatIsMissing_AndStaysTheRefusalItWas()
    {
        var response = SquidErrorResponses.From(new ReleaseWithoutSettingsException("variables", "variables", "it would start without them"));
        var before = SquidErrorResponses.From(new RecipeInputInvalidException("variables", "it would start without them"));

        (response.Code, response.Msg).ShouldBe((before.Code, before.Msg));
        response.ErrorKind.ShouldBe("release_without_settings");
        response.FieldErrors.ShouldHaveSingleItem().ShouldSatisfyAllConditions(f => f.Field.ShouldBe("variables"), f => f.Message.ShouldBe("variables"));
    }

    private static Exception Instance(Type type) => type == typeof(ValidationException) ? new ValidationException("invalid") : type == typeof(PackageScriptsNotRunException) ? new PackageScriptsNotRunException(["PreDeploy.sh"]) : (Exception)RuntimeHelpers.GetUninitializedObject(type.IsAbstract ? type.Assembly.GetTypes().First(t => type.IsAssignableFrom(t) && !t.IsAbstract) : type);

    private static string Json(SquidResponse response) => JsonSerializer.Serialize(response, response.GetType());

    private static (SquidResponse Response, string RetryAfter) Filter(Exception exception)
    {
        var context = new ExceptionContext(new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor()), []) { Exception = exception };

        new GlobalExceptionFilter().OnException(context);

        var retryAfter = context.HttpContext.Response.Headers.RetryAfter.ToString();

        return ((SquidResponse)context.Result.ShouldBeOfType<OkObjectResult>().Value, retryAfter == string.Empty ? null : retryAfter);
    }
}
