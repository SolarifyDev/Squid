using Squid.Core.Services.Deployments.ServerTask.Exceptions;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Squid.Api.Filters;
using Squid.Core.Services.Deployments.Process;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.OctopusImport.Exceptions;
using Squid.Core.Services.OctopusImport.Rest;
using Squid.Message.Enums.OctopusImport;
using Squid.Message.Models.OctopusImport;
using Squid.Message.Response;
using Squid.UnitTests.Services.OctopusImport;

namespace Squid.UnitTests.Filters;

public class GlobalExceptionFilterTests
{
    [Fact]
    public void OnException_AccountInUse_ReturnsConflictEnvelope_ListingTheUsers()
    {
        var exception = new Squid.Core.Services.Deployments.Account.Exceptions.DeploymentAccountInUseException(new[] { new Squid.Message.Models.Deployments.Usage.ResourceUsage { ResourceId = 5, UsedByKind = "deployment target", UsedById = 12, UsedByName = "k8s-prod" } });

        var context = Execute(exception);

        AssertEnvelope(context, HttpStatusCode.Conflict, exception.Message);
        exception.Message.ShouldBe("Cannot delete: Account 5 is used by deployment target 'k8s-prod' (ID 12). Remove or change those references first.");
    }

    [Fact]
    public void OnException_CertificateInUse_ReturnsConflictEnvelope()
    {
        var exception = new Squid.Core.Services.Deployments.Certificates.Exceptions.CertificateInUseException(new[] { new Squid.Message.Models.Deployments.Usage.ResourceUsage { ResourceId = 3, UsedByKind = "variable", UsedById = 40, UsedByName = "TlsCert (variable set Web)" } });

        AssertEnvelope(Execute(exception), HttpStatusCode.Conflict, exception.Message);
    }

    [Fact]
    public void OnException_ValidationFailure_ReturnsBadRequest_WithEachFieldError()
    {
        var exception = new FluentValidation.ValidationException(new[] { new FluentValidation.Results.ValidationFailure("ProviderConfig.ClusterName", "Enter the EKS cluster name."), new FluentValidation.Results.ValidationFailure("ClusterUrl", "Enter the URL.") });

        var response = Response(Execute(exception));

        response.Code.ShouldBe(HttpStatusCode.BadRequest);
        response.FieldErrors.ShouldBe(new[] { new SquidFieldError("ProviderConfig.ClusterName", "Enter the EKS cluster name."), new SquidFieldError("ClusterUrl", "Enter the URL.") });
    }

    // A client that closed the request (a long poll it stopped waiting for) is not a server failure: no error envelope, a 499 nobody reads.
    [Fact]
    public void OnException_CancelledBecauseTheClientClosedTheRequest_IsHandledQuietly()
    {
        using var aborted = new CancellationTokenSource();
        aborted.Cancel();

        var context = Execute(new OperationCanceledException(aborted.Token), aborted.Token);

        context.ExceptionHandled.ShouldBeTrue();
        context.Result.ShouldBeOfType<EmptyResult>();
        context.HttpContext.Response.StatusCode.ShouldBe(GlobalExceptionFilter.ClientClosedRequestStatus);
    }

    [Fact]
    public void OnException_ClosedByTheClient_AfterTheResponseStarted_LeavesTheStatusAlone()
    {
        using var aborted = new CancellationTokenSource();
        aborted.Cancel();

        var context = Execute(new OperationCanceledException(aborted.Token), aborted.Token, responseStarted: true);

        context.ExceptionHandled.ShouldBeTrue();
        context.HttpContext.Response.StatusCode.ShouldBe(200);
    }

    // A cancellation the client did not cause (a timeout inside the server) keeps the error path.
    [Fact]
    public void OnException_CancelledWhileTheClientIsStillThere_KeepsTheErrorEnvelope()
    {
        var context = Execute(new OperationCanceledException());

        context.Result.ShouldBeOfType<OkObjectResult>();
        context.HttpContext.Response.StatusCode.ShouldNotBe(GlobalExceptionFilter.ClientClosedRequestStatus);
    }

    [Fact]
    public void OnException_OtherFailure_HasNoFieldErrors()
    {
        Response(Execute(new InvalidOperationException("boom"))).FieldErrors.ShouldBeNull();
    }

    [Fact]
    public void OnException_WhenOctopusImportSessionIsMissing_ReturnsNotFoundEnvelopeWithHttp200()
    {
        var exception = new OctopusImportSessionNotFoundException(Guid.NewGuid());

        var context = Execute(exception);

        AssertEnvelope(context, HttpStatusCode.NotFound, exception.Message);
    }

    [Fact]
    public void OnException_WhenOctopusImportStateTransitionIsInvalid_ReturnsConflictEnvelopeWithHttp200()
    {
        var exception = new OctopusImportSessionStateTransitionException(
            OctopusImportSessionState.Uploaded,
            OctopusImportSessionState.Succeeded);

        var context = Execute(exception);

        AssertEnvelope(context, HttpStatusCode.Conflict, exception.Message);
    }

    [Fact]
    public void OnException_WhenOctopusImportUpdateIsConcurrent_ReturnsConflictEnvelopeWithHttp200()
    {
        var exception = new OctopusImportSessionConcurrencyException(Guid.NewGuid());

        var context = Execute(exception);

        AssertEnvelope(context, HttpStatusCode.Conflict, exception.Message);
    }

    [Fact]
    public void OnException_WhenRunbookNameConflicts_ReturnsConflictWithValidationCode()
    {
        var exception = new RunbookNameConflictException("Recovery");

        var context = Execute(exception);

        AssertEnvelope(context, HttpStatusCode.Conflict, exception.Message);
        var response = context.Result.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<RunbookValidationResponse>();
        response.ValidationCode.ShouldBe("runbook.name_conflict");
        response.ValidationField.ShouldBe("Name");
        response.FieldErrors.ShouldBe([new SquidFieldError("Name", exception.Message)]);
    }

    // A session past its maximum age conflicts with the request like any other closed session: start a new one.
    [Fact]
    public void OnException_ImportSessionPastMaxAge_ReturnsConflictEnvelope()
    {
        var exception = new OctopusImportSessionExpiredException(Guid.NewGuid(), DateTimeOffset.UtcNow, TimeSpan.FromHours(168));

        var context = Execute(exception);

        AssertEnvelope(context, HttpStatusCode.Conflict, exception.Message);
    }

    [Fact]
    public void OnException_WhenRunbookEntityIsMissing_ReturnsNotFoundEnvelope()
    {
        var exception = new RunbookEntityNotFoundException("Runbook", 21);

        var context = Execute(exception);

        AssertEnvelope(context, HttpStatusCode.NotFound, exception.Message);
    }

    [Fact]
    public void OnException_WhenProcessContextDoesNotMatch_ReturnsBadRequestWithoutMissingPermission()
    {
        var exception = new ProcessContextMismatchException("Runbook and process do not match.");

        var context = Execute(exception);

        context.ExceptionHandled.ShouldBeTrue();
        var response = context.Result.ShouldBeOfType<OkObjectResult>()
            .Value.ShouldBeOfType<SquidResponse>();
        response.Code.ShouldBe(HttpStatusCode.BadRequest);
        response.Msg.ShouldStartWith(exception.Message);
        response.MissingPermission.ShouldBeNull();
    }

    [Theory]
    [InlineData(true, HttpStatusCode.BadRequest)]
    [InlineData(false, HttpStatusCode.Conflict)]
    public void OnException_ProjectSelectionRefused_InvalidIsBadRequest_BeyondReadIsConflict(bool invalid, HttpStatusCode expected)
    {
        Exception exception = invalid ? new OctopusImportProjectSelectionInvalidException(OctopusImportProjectSelectionProblem.TooMany, "too many") : new OctopusImportProjectSelectionBeyondReadException(Guid.NewGuid());

        var context = Execute(exception);

        AssertEnvelope(context, expected, exception.Message);
    }

    public static IEnumerable<object[]> ServerSourceFailures()
    {
        foreach (var kind in Enum.GetValues<OctopusRestErrorKind>())
            yield return [new OctopusRestException(kind)];

        yield return [new OctopusImportSessionNotServerSourceException(Guid.NewGuid())];
        yield return [new OctopusImportHistoryServerMismatchException("server")];
        yield return [new OctopusImportApiKeyRestrictedException(new OctopusServerPermissionsDto { OctopusSpaceId = "Spaces-1", Restricted = ["VariableView"] })];
    }

    // A bad Octopus key is the caller's input error, never a Squid authentication failure (401 would sign the user out).
    [Theory]
    [MemberData(nameof(ServerSourceFailures))]
    public void OnException_WhenTheOctopusServerSourceFails_ReturnsBadRequestEnvelope(Exception exception)
    {
        var context = Execute(exception);

        AssertEnvelope(context, HttpStatusCode.BadRequest, exception.Message);
    }

    // A full disk on this Squid server is not the caller's input error: the envelope says so (507) with a fixed message that never
    // carries the server's file system layout.
    [Fact]
    public void OnException_ImportStorageFailure_InsufficientStorageEnvelope_NoPath()
    {
        var exception = new OctopusImportStorageException();

        var context = Execute(exception);

        AssertEnvelope(context, HttpStatusCode.InsufficientStorage, exception.Message);
        Response(context).Msg.ShouldNotContain("/");
    }

    // The import page decides how to recover (resume, reconnect, start again) from errorKind, never from the message text.
    [Theory]
    [MemberData(nameof(OctopusImportErrorKindsTests.ImportFailures), MemberType = typeof(OctopusImportErrorKindsTests))]
    public void OnException_ImportFailure_CarriesItsErrorKind(Exception exception, string expectedKind)
    {
        var context = Execute(exception);

        Response(context).ErrorKind.ShouldBe(expectedKind);
    }

    [Theory]
    [MemberData(nameof(OctopusImportErrorKindsTests.OtherFailures), MemberType = typeof(OctopusImportErrorKindsTests))]
    public void OnException_OtherFailure_HasNoErrorKind(Exception exception)
    {
        var context = Execute(exception);

        Response(context).ErrorKind.ShouldBeNull();
    }

    [Fact]
    public void ErrorKind_SerializedAsErrorKind()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new SquidResponse { ErrorKind = "Unreachable" });

        json.ShouldContain("\"errorKind\":\"Unreachable\"", Case.Sensitive);
    }

    [Fact]
    public void ValidationFields_SerializedAlongsideErrorKind()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new RunbookValidationResponse
        {
            ValidationCode = "runbook.name_conflict",
            ValidationField = "name",
            ErrorKind = "Unreachable"
        });

        json.ShouldContain("\"validationCode\":\"runbook.name_conflict\"", Case.Sensitive);
        json.ShouldContain("\"validationField\":\"name\"", Case.Sensitive);
        json.ShouldContain("\"errorKind\":\"Unreachable\"", Case.Sensitive);
    }

    private static SquidResponse Response(ExceptionContext context) => context.Result.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<SquidResponse>();

    private static ExceptionContext Execute(Exception exception, CancellationToken requestAborted = default, bool responseStarted = false)
    {
        var httpContext = new DefaultHttpContext { RequestAborted = requestAborted };

        if (responseStarted) httpContext.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpResponseFeature>(new StartedResponse());
        httpContext.Request.Method = HttpMethods.Get;
        httpContext.Request.Path = "/api/octopus-import/session";
        var actionContext = new ActionContext(
            httpContext,
            new RouteData(),
            new ActionDescriptor(),
            new ModelStateDictionary());
        var exceptionContext = new ExceptionContext(actionContext, [])
        {
            Exception = exception
        };

        new GlobalExceptionFilter().OnException(exceptionContext);
        return exceptionContext;
    }

    private static void AssertEnvelope(
        ExceptionContext context,
        HttpStatusCode expectedCode,
        string expectedMessage)
    {
        context.ExceptionHandled.ShouldBeTrue();
        var result = context.Result.ShouldBeOfType<OkObjectResult>();
        result.StatusCode.ShouldBe(StatusCodes.Status200OK);
        var response = result.Value.ShouldBeAssignableTo<SquidResponse>();
        response.Code.ShouldBe(expectedCode);
        response.Msg.ShouldBe(expectedMessage);
    }

    public static TheoryData<Exception, HttpStatusCode, string, string> IdempotencyFailures => new()
    {
        { new Squid.Core.Services.Idempotency.Exceptions.IdempotencyKeyInvalidException(), HttpStatusCode.BadRequest, "IdempotencyKeyInvalid", null },
        { new Squid.Core.Services.Idempotency.Exceptions.IdempotencyKeyReusedException("CreateEnvironmentCommand"), HttpStatusCode.UnprocessableEntity, "IdempotencyKeyReused", null },
        { new Squid.Core.Services.Idempotency.Exceptions.IdempotentRequestInFlightException("CreateEnvironmentCommand"), HttpStatusCode.Conflict, "IdempotentRequestInFlight", "1" },
    };

    [Theory]
    [MemberData(nameof(IdempotencyFailures))]
    public void IdempotencyFailures_MapToTheirStatus_ErrorKind_AndRetryAfter(Exception exception, HttpStatusCode code, string errorKind, string retryAfter)
    {
        var context = Execute(exception);

        AssertEnvelope(context, code, exception.Message);
        Response(context).ErrorKind.ShouldBe(errorKind);
        (string.IsNullOrEmpty(context.HttpContext.Response.Headers.RetryAfter) ? null : context.HttpContext.Response.Headers.RetryAfter.ToString()).ShouldBe(retryAfter);
    }

    public static TheoryData<Exception, string> AgentGateRefusals => new()
    {
        { new Squid.Core.Services.AiAgents.Exceptions.HumanOnlyOperationException("SubmitInterruptionCommand"), "HumanOnlyOperation" },
        { new Squid.Core.Services.AiAgents.Exceptions.InteractiveSessionRequiredException("SubmitInterruptionCommand"), "InteractiveSessionRequired" },
        { new Squid.Core.Services.AiAgents.Exceptions.AiAgentAccessDisabledException(1), "AiAgentAccessDisabled" },
        { new Squid.Core.Services.AiAgents.Exceptions.AiAgentWritesDisabledException(1, "SubmitInterruptionCommand"), "AiAgentWritesDisabled" },
        { new Squid.Core.Services.AiAgents.Exceptions.NotAvailableToAiAgentsException("SubmitInterruptionCommand"), "NotAvailableToAiAgents" },
    };

    public static TheoryData<Exception, string> AgentPreconditions => new()
    {
        { new Squid.Core.Services.AiAgents.Exceptions.PlanRequiredException("CreateDeploymentCommand", Squid.Message.Enums.ChangeRisk.High), "PlanRequired" },
        { new Squid.Core.Services.AiAgents.Exceptions.IdempotencyKeyRequiredException("CreateDeploymentCommand"), "IdempotencyKeyRequired" },
    };

    [Theory]
    [MemberData(nameof(AgentPreconditions))]
    public void AgentPreconditions_Map428_WithTheirErrorKind_AndTellWhatToDo(Exception exception, string errorKind)
    {
        var context = Execute(exception);

        AssertEnvelope(context, HttpStatusCode.PreconditionRequired, exception.Message);
        Response(context).ErrorKind.ShouldBe(errorKind);
        Response(context).Msg.ShouldNotContain("CreateDeploymentCommand");
        Response(context).Msg.ShouldContain(errorKind == "PlanRequired" ? "api/v2/plans" : "Idempotency-Key");
    }

    [Theory]
    [MemberData(nameof(AgentGateRefusals))]
    public void AgentGateRefusals_Map403_WithTheirErrorKind_AndNoPermissionHints(Exception exception, string errorKind)
    {
        var context = Execute(exception);

        AssertEnvelope(context, HttpStatusCode.Forbidden, exception.Message);
        Response(context).ErrorKind.ShouldBe(errorKind);
        Response(context).MissingPermission.ShouldBeNull("no permission would let an AI agent do this");
        Response(context).Msg.ShouldNotContain("SubmitInterruptionCommand");
    }

    public static TheoryData<Exception, HttpStatusCode, string> PlanRefusals => new()
    {
        { new Squid.Core.Services.Plans.Exceptions.PlanTokenInvalidException(), HttpStatusCode.BadRequest, "PlanTokenInvalid" },
        { new Squid.Core.Services.Plans.Exceptions.PlanExpiredException(DateTimeOffset.UnixEpoch), HttpStatusCode.Conflict, "PlanExpired" },
        { new Squid.Core.Services.Plans.Exceptions.PlanRequestMismatchException(), HttpStatusCode.UnprocessableEntity, "PlanRequestMismatch" },
        { new Squid.Core.Services.Plans.Exceptions.PlanDriftedException(), HttpStatusCode.Conflict, "PlanDrifted" },
        { new Squid.Core.Services.Plans.Exceptions.PlanApplyInProgressException("abc"), HttpStatusCode.Conflict, "PlanApplyInProgress" },
    };

    [Theory]
    [MemberData(nameof(PlanRefusals))]
    public void PlanRefusals_MapToTheirStatus_AndStableErrorKind(Exception exception, HttpStatusCode code, string errorKind)
    {
        var context = Execute(exception);

        AssertEnvelope(context, code, exception.Message);
        Response(context).ErrorKind.ShouldBe(errorKind);
    }

    [Fact]
    public void ConfirmationRequired_Is409_AndCarriesThePlanSummaryAsData()
    {
        var confirmation = new Squid.Message.Models.Plans.PlanConfirmationDto { PlanId = "plan-1", Risk = Squid.Message.Enums.ChangeRisk.High, Operations = [new() { Ref = "drop", OperationId = "Environment_DeleteEnvironments", Summary = "Delete environments." }] };

        var context = Execute(new Squid.Core.Services.Plans.Exceptions.PlanConfirmationRequiredException(confirmation));

        var response = context.Result.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<SquidResponse<Squid.Message.Models.Plans.PlanConfirmationDto>>();
        response.Code.ShouldBe(HttpStatusCode.Conflict);
        response.ErrorKind.ShouldBe("ConfirmationRequired");
        response.Data.ShouldBeSameAs(confirmation);
    }

    [Fact]
    public void ImportedReadOnly_409()
    {
        var exception = new ImportedServerTaskReadOnlyException(42);

        var context = Execute(exception);

        AssertEnvelope(context, HttpStatusCode.Conflict, exception.Message);
    }

    private sealed class StartedResponse : Microsoft.AspNetCore.Http.Features.HttpResponseFeature
    {
        public override bool HasStarted => true;
    }
}
