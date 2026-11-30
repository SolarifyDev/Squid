using Squid.Core.Middlewares.SpaceScope;
using Squid.Core.Services.Deployments.ServerTask.Exceptions;
using Squid.Core.Services.Teams.Exceptions;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Squid.Api.Filters;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.OctopusImport.Exceptions;
using Squid.Core.Services.OctopusImport.Rest;
using Squid.Message.Enums;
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

    [Fact]
    public void BearerChallengeResultFilter_AddsBearerToUnauthorizedResult()
    {
        var httpContext = new DefaultHttpContext();
        var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());
        var resultContext = new ResultExecutingContext(actionContext, [], new UnauthorizedObjectResult(new SquidResponse { Code = HttpStatusCode.Unauthorized }), new object());

        new BearerChallengeResultFilter().OnResultExecuting(resultContext);

        httpContext.Response.Headers.WWWAuthenticate.ToString().ShouldBe("Bearer");
    }

    [Fact]
    public void BearerChallengeResultFilter_AddsBearerToBodylessUnauthorizedResult()
    {
        var httpContext = new DefaultHttpContext();
        var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());
        var resultContext = new ResultExecutingContext(actionContext, [], new UnauthorizedResult(), new object());

        new BearerChallengeResultFilter().OnResultExecuting(resultContext);

        httpContext.Response.Headers.WWWAuthenticate.ToString().ShouldBe("Bearer");
    }

    [Fact]
    public void BearerChallengeResultFilter_PreservesExistingChallenge()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Response.Headers.WWWAuthenticate = "ApiKey error=\"invalid_token\"";
        var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());
        var resultContext = new ResultExecutingContext(actionContext, [], new UnauthorizedObjectResult(new SquidResponse { Code = HttpStatusCode.Unauthorized }), new object());

        new BearerChallengeResultFilter().OnResultExecuting(resultContext);

        httpContext.Response.Headers.WWWAuthenticate.ToString().ShouldBe("ApiKey error=\"invalid_token\"");
    }

    [Fact]
    public void OnException_OtherFailure_HasNoFieldErrors()
    {
        Response(Execute(new InvalidOperationException("boom"))).FieldErrors.ShouldBeNull();
    }

    [Fact]
    public void OnException_WhenOctopusImportSessionIsMissing_ReturnsNotFoundStatusAndEnvelope()
    {
        var exception = new OctopusImportSessionNotFoundException(Guid.NewGuid());

        var context = Execute(exception);

        AssertEnvelope(context, HttpStatusCode.NotFound, exception.Message);
    }

    [Fact]
    public void OnException_WhenOctopusImportStateTransitionIsInvalid_ReturnsConflictStatusAndEnvelope()
    {
        var exception = new OctopusImportSessionStateTransitionException(
            OctopusImportSessionState.Uploaded,
            OctopusImportSessionState.Succeeded);

        var context = Execute(exception);

        AssertEnvelope(context, HttpStatusCode.Conflict, exception.Message);
    }

    [Fact]
    public void OnException_WhenOctopusImportUpdateIsConcurrent_ReturnsConflictStatusAndEnvelope()
    {
        var exception = new OctopusImportSessionConcurrencyException(Guid.NewGuid());

        var context = Execute(exception);

        AssertEnvelope(context, HttpStatusCode.Conflict, exception.Message);
    }

    // A session past its maximum age conflicts with the request like any other closed session: start a new one.
    [Fact]
    public void OnException_ImportSessionPastMaxAge_ReturnsConflictEnvelope()
    {
        var exception = new OctopusImportSessionExpiredException(Guid.NewGuid(), DateTimeOffset.UtcNow, TimeSpan.FromHours(168));

        var context = Execute(exception);

        AssertEnvelope(context, HttpStatusCode.Conflict, exception.Message);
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

    public static IEnumerable<object[]> ErrorStatusMappings()
    {
        yield return [new ServerTaskNotFoundException(42), HttpStatusCode.NotFound];
        yield return [new ServerTaskStateTransitionException("Executing", "Cancelled"), HttpStatusCode.Conflict];
        yield return [new ServerTaskAwaitingInterruptionException(42), HttpStatusCode.Conflict];
        yield return [new ServerTaskForceCancelNotReadyException(42, TimeSpan.FromSeconds(15)), HttpStatusCode.Conflict];
        yield return [new TeamNotFoundException(7), HttpStatusCode.NotFound];
        yield return [new TeamRuleConflictException("Cannot modify a built-in team"), HttpStatusCode.Conflict];
        yield return [new CrossSpaceAccessDeniedException(3, 9), HttpStatusCode.Forbidden];
        yield return [new InvalidOperationException("Unexpected failure"), HttpStatusCode.InternalServerError];
    }

    [Theory]
    [MemberData(nameof(ErrorStatusMappings))]
    public void OnException_MapsTheExceptionToItsRealHttpStatusAndMatchingBodyCode(Exception exception, HttpStatusCode expectedCode)
    {
        var context = Execute(exception);

        AssertEnvelope(context, expectedCode, exception.Message);
    }

    [Fact]
    public void OnException_WhenPermissionIsDenied_ReturnsForbiddenWithPermissionGuidance()
    {
        var exception = new PermissionDeniedException(Permission.MachineCreate, "The caller cannot create machines.");

        var context = Execute(exception);

        AssertStatus(context, HttpStatusCode.Forbidden);
        var response = Response(context);
        response.MissingPermission.ShouldBe(nameof(Permission.MachineCreate));
        response.SuggestedRoles.ShouldBe(["Space Owner", "Environment Manager"]);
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

    private static SquidResponse Response(ExceptionContext context) => context.Result.ShouldBeOfType<ObjectResult>().Value.ShouldBeOfType<SquidResponse>();

    private static ExceptionContext Execute(Exception exception)
    {
        var httpContext = new DefaultHttpContext();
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
        AssertStatus(context, expectedCode);
        Response(context).Msg.ShouldBe(expectedMessage);
    }

    private static void AssertStatus(ExceptionContext context, HttpStatusCode expectedCode)
    {
        var result = context.Result.ShouldBeOfType<ObjectResult>();
        result.StatusCode.ShouldBe((int)expectedCode);
        var response = result.Value.ShouldBeOfType<SquidResponse>();
        response.Code.ShouldBe(expectedCode);
        result.StatusCode.ShouldBe((int)response.Code);
    }

    [Fact]
    public void ImportedReadOnly_409()
    {
        var exception = new ImportedServerTaskReadOnlyException(42);

        var context = Execute(exception);

        AssertEnvelope(context, HttpStatusCode.Conflict, exception.Message);
    }
}
