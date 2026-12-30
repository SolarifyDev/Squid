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
using Squid.Message.Models.Plans;
using Squid.Message.Response;

namespace Squid.UnitTests.Mcp;

/// <summary>The one line an agent reads after a failure: one row per error kind it can meet through the tools, then per status code.</summary>
public class McpNextStepsTests
{
    public static IEnumerable<object[]> Rows() =>
    [
        [new HumanOnlyOperationException("X"), HttpStatusCode.Forbidden, McpNextSteps.TellTheUser],
        [new AiAgentAccessDisabledException(1), HttpStatusCode.Forbidden, "disabled"],
        [new AiAgentWritesDisabledException(1, "X"), HttpStatusCode.Forbidden, "only read"],
        [new AiAgentSpaceUnresolvedException("X"), HttpStatusCode.Forbidden, "Pass spaceId"],
        [new OperationChangesStateException("squid_call_read", "X_Y"), HttpStatusCode.BadRequest, "squid_preview_plan"],
        [new PlanRequiredException("X", ChangeRisk.High), HttpStatusCode.PreconditionRequired, "squid_preview_plan"],
        [new PlanConfirmationRequiredException(new PlanConfirmationDto { PlanId = "p-1" }), HttpStatusCode.Conflict, "confirmedPlanId \"p-1\""],
        [new PlanConfirmationRequiredException(new PlanConfirmationDto { PlanId = "p-1", OnlyInSquid = true }), HttpStatusCode.Conflict, McpNextSteps.ApproveInSquid],
        [new PlanDriftedException(), HttpStatusCode.Conflict, McpNextSteps.PreviewAgain],
        [new Squid.Core.Services.Machines.Exceptions.TargetEnrollmentTicketUsedException(), HttpStatusCode.Conflict, "squid_plan_enroll_target"],
        [new Squid.Core.Services.Machines.Exceptions.TargetEnrollmentTicketExpiredException(DateTimeOffset.UtcNow), HttpStatusCode.Gone, "squid_plan_enroll_target"],
        [new Squid.Core.Services.Machines.Exceptions.TargetEnrollmentTicketInvalidException(), HttpStatusCode.Forbidden, "squid_plan_enroll_target"],
        [new Squid.Core.Services.Machines.Exceptions.TargetEnrollmentTicketRevokedException(DateTimeOffset.UtcNow), HttpStatusCode.Forbidden, "revoked"],
        [new Squid.Core.Services.Machines.Exceptions.TargetEnrollmentOutsideTicketException("roles"), HttpStatusCode.Forbidden, "exactly as Squid gave it"],
        [new Squid.Core.Services.Machines.Exceptions.TargetEnrollmentServerUrlMissingException("serverUrl", "ServerUrl:ExternalUrl"), HttpStatusCode.BadRequest, "pass serverUrl"],
        [new PlanExpiredException(DateTimeOffset.UtcNow), HttpStatusCode.Conflict, McpNextSteps.PreviewAgain],
        [new PlanRequestMismatchException(), HttpStatusCode.UnprocessableEntity, McpNextSteps.PreviewAgain],
        [new PlanTokenInvalidException(), HttpStatusCode.BadRequest, McpNextSteps.PreviewAgain],
        [new McpRequestStateInvalidException(), HttpStatusCode.BadRequest, "squid_apply_plan again"],
        [new PlanApplyInProgressException("p-1"), HttpStatusCode.Conflict, "same arguments"],
        [new Squid.Core.Services.Idempotency.Exceptions.IdempotencyKeyReusedException("X"), HttpStatusCode.UnprocessableEntity, "new idempotencyKey"],
        [new PlanOperationRejectedException(PlanIssueCodes.UnknownOperation, "no"), HttpStatusCode.BadRequest, "squid_search_operations"],
        [new PlanOperationRejectedException(PlanIssueCodes.MissingRouteValue, "no"), HttpStatusCode.BadRequest, "squid_describe_operation"],
        [new PermissionDeniedException(Permission.ProjectView, "no"), HttpStatusCode.Forbidden, "ProjectView"],
        [new ValidationException([new ValidationFailure("Take", "too big")]), HttpStatusCode.BadRequest, "Fix /take"],
        [new InvalidOperationException("boom"), HttpStatusCode.InternalServerError, "do not retry blindly"]
    ];

    [Fact]
    public void TheReleaseIssues_SendTheAgentToTheReleaseList_NeverToAGuess()
    {
        McpNextSteps.ForKind(PlanIssueCodes.ReleaseNotFound).ShouldContain(McpTools.ListReleases);
        McpNextSteps.ForKind(PlanIssueCodes.ReleaseNotFound).ShouldContain("never guess a releaseId");
        McpNextSteps.ForKind(PlanIssueCodes.ReleaseVersionMismatch).ShouldContain(McpTools.ListReleases);
        McpNextSteps.ForKind(PlanIssueCodes.ReleaseVersionMismatch).ShouldContain("never deploy another version");
        McpNextSteps.ForKind(PlanIssueCodes.ReleaseVersionExists).ShouldContain("deploy that release");
        McpNextSteps.ForKind(PlanIssueCodes.ReleaseVersionExists).ShouldContain("do not create it again");
    }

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

    // An applied enrollment ticket: run the command (shell or person), then confirm the target; a stored replay holds no command.
    [Fact]
    public void AnAppliedEnrollmentTicket_SaysToRunItsCommand_ThenListTargets()
    {
        var ticket = new Squid.Message.Commands.Machine.TargetEnrollmentTicketDto { ExpiresAt = DateTimeOffset.UtcNow, InstallCommands = [new Squid.Message.Commands.Machine.EnrollmentInstallCommand { Content = "helm ..." }] };
        var applied = new ApplyPlanResultDto { Status = Squid.Message.Enums.Plans.PlanApplyStatus.Applied, Operations = [new PlanOperationResultDto { Data = ticket }] };

        McpNextSteps.ForApplied(applied).ShouldContain(McpTools.ListTargets);
        McpNextSteps.ForApplied(applied).ShouldContain("give it to the user");
        McpNextSteps.ForEnrollmentTicket(new Squid.Message.Commands.Machine.TargetEnrollmentTicketDto()).ShouldContain(McpTools.PlanEnrollTarget);
    }
}
