using System.Net;
using FluentValidation;
using FluentValidation.Results;
using Squid.Api.Errors;
using Squid.Api.Mcp;
using Squid.Api.Mcp.Exceptions;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.UnitTests.Mcp;

/// <summary>The one line an agent reads after a failure: one row per error kind it can meet through the read tools, then per status code.</summary>
public class McpNextStepsTests
{
    public static IEnumerable<object[]> Rows() =>
    [
        [new HumanOnlyOperationException("X"), HttpStatusCode.Forbidden, McpNextSteps.TellTheUser],
        [new AiAgentAccessDisabledException(1), HttpStatusCode.Forbidden, "disabled"],
        [new AiAgentWritesDisabledException(1, "X"), HttpStatusCode.Forbidden, "only read"],
        [new AiAgentSpaceUnresolvedException("X"), HttpStatusCode.Forbidden, "Pass spaceId"],
        [new OperationChangesStateException("squid_call_read", "X_Y"), HttpStatusCode.BadRequest, "only read"],
        [new PlanOperationRejectedException(PlanIssueCodes.UnknownOperation, "no"), HttpStatusCode.BadRequest, "squid_search_operations"],
        [new PlanOperationRejectedException(PlanIssueCodes.MissingRouteValue, "no"), HttpStatusCode.BadRequest, "squid_describe_operation"],
        [new PermissionDeniedException(Permission.ProjectView, "no"), HttpStatusCode.Forbidden, "ProjectView"],
        [new ValidationException([new ValidationFailure("Take", "too big")]), HttpStatusCode.BadRequest, "Fix Take"],
        [new InvalidOperationException("boom"), HttpStatusCode.InternalServerError, "do not retry blindly"]
    ];

    [Theory]
    [MemberData(nameof(Rows))]
    public void EachFailure_HasItsCodeAndNextStep(Exception exception, HttpStatusCode code, string nextStep)
    {
        var envelope = SquidErrorResponses.From(exception);

        envelope.Code.ShouldBe(code);
        McpNextSteps.For(envelope, exception).ShouldContain(nextStep);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "Check the id")]
    [InlineData(HttpStatusCode.Conflict, "read it again")]
    [InlineData(HttpStatusCode.Unauthorized, "not allowed")]
    public void AStatusWithoutAKind_HasItsOwnNextStep(HttpStatusCode code, string nextStep)
    {
        McpNextSteps.For(new SquidResponse { Code = code }, null).ShouldContain(nextStep);
    }

    [Fact]
    public void ARejectedOperation_IsAClientError_WithItsIssueCodeAsKind()
    {
        var envelope = SquidErrorResponses.From(new PlanOperationRejectedException(PlanIssueCodes.InvalidBody, "bad"));

        envelope.Code.ShouldBe(HttpStatusCode.BadRequest);
        envelope.ErrorKind.ShouldBe(PlanIssueCodes.InvalidBody);
    }
}
