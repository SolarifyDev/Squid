using Squid.Api.Mcp;
using Squid.Message.Commands.OctopusImport;
using Squid.Message.Enums.OctopusImport;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.OctopusImport;
using Squid.Message.Models.Plans;
using Squid.Message.Requests.OctopusImport;

namespace Squid.UnitTests.Mcp;

/// <summary>What an agent is told to do after it confirmed an Octopus import, and after each wait for one.</summary>
public class McpImportNextStepsTests
{
    private static readonly Guid Session = Guid.NewGuid();
    private static readonly Guid Attempt = Guid.NewGuid();

    [Theory]
    [InlineData(OctopusImportSessionState.Validated, true)]
    [InlineData(OctopusImportSessionState.Importing, true)]
    [InlineData(OctopusImportSessionState.Succeeded, false)]
    [InlineData(OctopusImportSessionState.Failed, false)]
    public void AnImportThatStillRuns_IsToBeWaitedFor_PastTheFailureBefore(OctopusImportSessionState state, bool waits)
    {
        var session = new OctopusImportSessionDto { SessionId = Session, State = state, LastConfirmationFailure = new OctopusImportConfirmationFailureDto { AttemptId = Attempt } };

        var next = McpNextSteps.ForApplied(new ApplyPlanResultDto { Status = PlanApplyStatus.Applied, Operations = [new PlanOperationResultDto { Data = new ConfirmOctopusImportResponseData { Session = session } }] });

        next.Contains($"squid_wait_import: sessionId {Session}, afterAttemptId {Attempt}").ShouldBe(waits, next);
    }

    [Theory]
    [InlineData(OctopusImportRunState.Running, OctopusImportSessionState.Importing, true, "how far the import is")]
    [InlineData(OctopusImportRunState.NotStarted, OctopusImportSessionState.Validated, true, "Nothing is being imported")]
    [InlineData(OctopusImportRunState.Finished, OctopusImportSessionState.Succeeded, false, "ended well")]
    [InlineData(OctopusImportRunState.Finished, OctopusImportSessionState.Validated, false, "ask before you confirm it again")]
    [InlineData(OctopusImportRunState.Finished, OctopusImportSessionState.Failed, false, "The import ended: Failed")]
    [InlineData(OctopusImportRunState.Finished, OctopusImportSessionState.Expired, false, "The import ended: Expired")]
    public void EachAnswer_SaysWhetherToWaitOn(OctopusImportRunState state, OctopusImportSessionState sessionState, bool again, string says)
    {
        var next = McpNextSteps.ForRead(new OctopusImportRunDto { SessionId = Session, State = state, SessionState = sessionState, AfterAttemptId = Attempt });

        next.ShouldContain(says);
        next.Contains($"call squid_wait_import again with sessionId {Session}, afterAttemptId {Attempt}").ShouldBe(again);
    }
}
