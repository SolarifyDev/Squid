using System.Net;
using FluentValidation;
using Microsoft.AspNetCore.Mvc.Filters;
using Serilog;
using Squid.Api.Routing;
using Squid.Core.Middlewares.DryRun;
using Squid.Core.Services.Account.ApiKeys.Exceptions;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Account.Exceptions;
using Squid.Core.Services.Deployments.Certificates.Exceptions;
using Squid.Core.Services.Deployments.ExternalFeeds.Exceptions;
using Squid.Core.Services.Deployments.ServerTask.Exceptions;
using Squid.Core.Services.Deployments.Variables.Exceptions;
using Squid.Core.Services.Idempotency.Exceptions;
using Squid.Core.Services.Machines.Exceptions;
using Squid.Core.Services.OctopusImport.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.Storage.Exceptions;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Core.Services.TargetTags.Exceptions;
using Squid.Core.Services.OctopusImport.Rest;
using Squid.Core.Services.Packages.Versioning.Exceptions;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Message.Models.Plans;
using Squid.Message.Response;

namespace Squid.Api.Filters;

public class GlobalExceptionFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        var statusCode = context.Exception switch
        {
            ValidationException => HttpStatusCode.BadRequest,
            UnauthorizedAccessException => HttpStatusCode.Unauthorized,
            PermissionDeniedException => HttpStatusCode.Forbidden,
            ResourceNotFoundException => HttpStatusCode.NotFound,
            RoleAssignmentInAnotherSpaceException => HttpStatusCode.BadRequest,
            SystemRoleAssignmentToSpaceTeamException => HttpStatusCode.BadRequest,
            RoleScopeInAnotherSpaceException => HttpStatusCode.BadRequest,
            MachineNotFoundException => HttpStatusCode.NotFound,
            PackageVersionFeedNotFoundException => HttpStatusCode.NotFound,
            PackageVersionTemplateException => HttpStatusCode.BadRequest,
            MachineNameConflictException => HttpStatusCode.Conflict,
            DeploymentAccountInUseException => HttpStatusCode.Conflict,
            DeploymentAccountNotFoundException => HttpStatusCode.NotFound,
            CertificateInUseException => HttpStatusCode.Conflict,
            MachineEndpointUpdateNotApplicableException => HttpStatusCode.BadRequest,
            OctopusImportSessionNotFoundException => HttpStatusCode.NotFound,
            OctopusImportSessionStateTransitionException => HttpStatusCode.Conflict,
            OctopusImportSessionConcurrencyException => HttpStatusCode.Conflict,
            OctopusImportSessionExpiredException => HttpStatusCode.Conflict,
            ImportedServerTaskReadOnlyException => HttpStatusCode.Conflict,
            VariableSetVersionConflictException => HttpStatusCode.Conflict,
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
            PackageTooLargeException => HttpStatusCode.RequestEntityTooLarge,
            EmptyPackageUploadException => HttpStatusCode.BadRequest,
            UnsupportedPackageFormatException => HttpStatusCode.BadRequest,
            PackageArchiveRejectedException => HttpStatusCode.BadRequest,
            PackageIdRequiredException => HttpStatusCode.BadRequest,
            InvalidPackageIdException => HttpStatusCode.BadRequest,
            PackageVersionAlreadyExistsException => HttpStatusCode.Conflict,
            PackageVersionInUseException => HttpStatusCode.Conflict,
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
            PublishRecipeUnknownException => HttpStatusCode.BadRequest,
            PublishNoRecipeFitsException => HttpStatusCode.BadRequest,
            PublishDefaultsMissingException => HttpStatusCode.BadRequest,
            PublishProjectNameConflictException => HttpStatusCode.Conflict,
            PublishTargetRolesConflictException => HttpStatusCode.Conflict,
            PackageStoreConcurrentChangeException => HttpStatusCode.Conflict,
            InvalidPackageBlobKeyException => HttpStatusCode.BadRequest,
            PackageBlobNotFoundException => HttpStatusCode.NotFound,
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
            PlanRequiredException => HttpStatusCode.PreconditionRequired,
            IdempotencyKeyRequiredException => HttpStatusCode.PreconditionRequired,
            PlanTokenInvalidException => HttpStatusCode.BadRequest,
            PlanExpiredException => HttpStatusCode.Conflict,
            PlanRequestMismatchException => HttpStatusCode.UnprocessableEntity,
            PlanDriftedException => HttpStatusCode.Conflict,
            PlanConfirmationRequiredException => HttpStatusCode.Conflict,
            PlanApplyInProgressException => HttpStatusCode.Conflict,
            _ => HttpStatusCode.InternalServerError
        };

        statusCode = ConflictRule.ForException(context.HttpContext, context.Exception, NotFoundRule.ForException(context.HttpContext, context.Exception, statusCode));

        LogException(context);

        var message = context.Exception.InnerException != null
            ? $"{context.Exception.Message} → {context.Exception.InnerException.Message}"
            : context.Exception.Message;

        var response = ResponseFor(context.Exception);

        response.Code = statusCode;
        response.Msg = message;
        response.ErrorKind = OctopusImportErrorKinds.Of(context.Exception) ?? IdempotencyErrorKind(context.Exception) ?? AgentGateErrorKind(context.Exception) ?? PlanErrorKind(context.Exception);

        if (context.Exception is IdempotentRequestInFlightException) context.HttpContext.Response.Headers.RetryAfter = IdempotentRequestInFlightException.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);

        if (context.Exception is PlanApplyInProgressException) context.HttpContext.Response.Headers.RetryAfter = PlanApplyInProgressException.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);

        // PR 2 (1.7.0): when the failure is a permission denial, enrich the
        // response with the missing permission name + the built-in roles that
        // grant it. Tentacle CLI and install-script consumers read these
        // structured fields and emit operator-actionable hints — without this,
        // every 403 is a bare "permission denied" that operators have to debug
        // by reading server source.
        if (context.Exception is PermissionDeniedException permissionEx)
        {
            EnrichForPermissionDenial(response, permissionEx);
        }

        if (context.Exception is ValidationException validationEx)
            response.FieldErrors = validationEx.Errors.Select(e => new SquidFieldError(e.PropertyName, e.ErrorMessage)).ToList();

        context.Result = new OkObjectResult(response);
        context.ExceptionHandled = true;
    }

    // A dry run is stopped and caught by whoever sent it; one that gets here is a bug (500), but not a failure of the request to log as an error.
    private static void LogException(ExceptionContext context)
    {
        if (context.Exception is DryRunHaltException)
        {
            Log.Warning("A dry run reached the exception filter on {Method} {Path}: {Message}", context.HttpContext.Request.Method, context.HttpContext.Request.Path, context.Exception.Message);
            return;
        }

        Log.Error(context.Exception, "Unhandled exception on {Method} {Path}", context.HttpContext.Request.Method, context.HttpContext.Request.Path);
    }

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

    // A plan waiting for a person's confirmation answers the plan's summary as data, for the AI agent to show before it sends the apply again.
    private static SquidResponse ResponseFor(Exception exception) => exception is PlanConfirmationRequiredException confirmation ? new SquidResponse<PlanConfirmationDto> { Data = confirmation.Confirmation } : new SquidResponse();

    private static string PlanErrorKind(Exception exception) => exception switch
    {
        PlanTokenInvalidException => PlanTokenInvalidException.ErrorKind,
        PlanExpiredException => PlanExpiredException.ErrorKind,
        PlanRequestMismatchException => PlanRequestMismatchException.ErrorKind,
        PlanDriftedException => PlanDriftedException.ErrorKind,
        PlanConfirmationRequiredException => PlanConfirmationRequiredException.ErrorKind,
        PlanApplyInProgressException => PlanApplyInProgressException.ErrorKind,
        _ => null
    };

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
