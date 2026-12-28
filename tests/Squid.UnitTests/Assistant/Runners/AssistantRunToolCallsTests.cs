using System.Linq;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using Squid.Api.Assistant;
using Squid.Api.Assistant.Exceptions;
using Squid.Api.Assistant.Runners;
using Squid.Api.Mcp;
using Squid.Core.Services.Assistant.Runners;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Plans.Approvals;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.Plans;
using Squid.UnitTests.Assistant.Runs;

namespace Squid.UnitTests.Assistant.Runners;

/// <summary>
/// What the harness's Squid tool calls do on the server: every call is recorded (started, answered) by the server itself, runs through the assistant's own executor as the run's user in the run's space, an apply that needs a person's approval is remembered for the run (and no
/// second one of the attempt runs), and what the tools list is only what the allowlist allows.
/// </summary>
public class AssistantRunToolCallsTests
{
    private const string ApplyArguments = "{\"token\":\"t\"}";
    private const string RefusedJson = "{\"errorKind\":\"ConfirmationRequired\",\"data\":{\"planId\":\"plan-1\"}}";

    private readonly Mock<IAssistantLocalRunStore> _local = new();
    private readonly Mock<IPlanApprovals> _approvals = new();
    private readonly List<AssistantToolCall> _calls = [];
    private readonly AssistantRunIdentity _run = new(Guid.NewGuid(), Guid.NewGuid(), 2, 42, 7, Guid.NewGuid(), "antigravity");

    private Func<AssistantToolCall, AssistantToolResult> _answer = _ => new AssistantToolResult("ok", false, null);
    private bool _alreadyWaiting;
    private bool _held = true;
    private string _recordedPlan;
    private string _recordedText;
    private RunEvent _recordedFinish;
    private RunEvent _recordedStart;

    public AssistantRunToolCallsTests()
    {
        _local.Setup(l => l.BeginToolCallAsync(_run.RunId, 2, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<RunEvent>(), It.IsAny<CancellationToken>())).Callback((Guid _, int _, string _, string _, string _, RunEvent started, CancellationToken _) => _recordedStart = started).ReturnsAsync(() => new ToolCallBegun(_held, _alreadyWaiting));
        _local.Setup(l => l.FinishToolCallAsync(_run.RunId, 2, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<RunEvent>(), It.IsAny<CancellationToken>())).Callback((Guid _, int _, string _, string text, bool _, string plan, RunEvent finished, CancellationToken _) => { _recordedText = text; _recordedPlan = plan; _recordedFinish = finished; }).ReturnsAsync(() => _held);
        _approvals.Setup(a => a.GetAsync("plan-1", 42, It.IsAny<CancellationToken>())).ReturnsAsync(() => new PlanApprovalDto { PlanId = "plan-1", Status = PlanApprovalStatus.Pending, RunId = _run.RunId });
    }

    private AssistantRunToolCalls Calls(McpToolDefinition[] definitions = null) => new(_local.Object, new ScriptedToolExecutor(c => { _calls.Add(c); return _answer(c); }), _approvals.Object, new McpToolCatalog(null, null, null, definitions ?? [McpToolDefinition.NamedRead("squid_call_read", "Read", "reads")]));

    private static Dictionary<string, JsonElement> Args(string json) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);

    private static string TextOf(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    [Fact]
    public async Task ACall_IsRecordedStartedAndAnswered_RunsAsTheRunsUserInItsSpace_AndTheHarnessGetsTheToolsOwnAnswer()
    {
        _answer = _ => new AssistantToolResult("context text", false, "{\"data\":{\"x\":1}}");

        var result = await Calls().CallAsync(_run, "squid_call_read", Args("{\"operationId\":\"x\",\"spaceId\":99}"), null, CancellationToken.None);

        _calls.Single().UserId.ShouldBe(42);
        _calls.Single().SpaceId.ShouldBe(7, "the space is the run's; the executor replaces any spaceId the harness wrote");
        _calls.Single().RunId.ShouldBe(_run.RunId);
        _calls.Single().ToolName.ShouldBe("squid_call_read");
        TextOf(result).ShouldBe("context text");
        result.IsError.ShouldBe(false);
        result.StructuredContent!.Value.GetProperty("data").GetProperty("x").GetInt32().ShouldBe(1);
        _recordedStart.Kind.ShouldBe(AssistantEventKinds.ToolStarted);
        _recordedFinish.Kind.ShouldBe(AssistantEventKinds.ToolFinished);
        _recordedText.ShouldBe("context text");
        _recordedPlan.ShouldBeNull();
        JsonDocument.Parse(_recordedFinish.PayloadJson).RootElement.GetProperty("name").GetString().ShouldBe("squid_call_read");
    }

    [Fact]
    public async Task ACallThatWaitsForATask_SaysWhichWhenItStarts()
    {
        _answer = _ => new AssistantToolResult("still running", false, null);

        await Calls().CallAsync(_run, "squid_wait_task", Args("{\"taskId\":42}"), null, CancellationToken.None);

        JsonDocument.Parse(_recordedStart.PayloadJson).RootElement.GetProperty("taskId").GetInt32().ShouldBe(42);
    }

    [Fact]
    public async Task ACallFromAHarness_IsMarkedHttpBound_SoAWaitInsideAToolIsCappedLikeAnyMcpClients()
    {
        await Calls().CallAsync(_run, "squid_call_read", Args("{}"), null, CancellationToken.None);

        _calls.Single().HttpBound.ShouldBeTrue();
    }

    [Fact]
    public async Task AnApplyTheServerRefusedForWantOfApproval_IsRemembered_AndHasNoFinishedEventYet()
    {
        _answer = _ => new AssistantToolResult("Nothing changed. The person was asked to approve", true, RefusedJson);

        var result = await Calls().CallAsync(_run, "squid_apply_plan", Args(ApplyArguments), null, CancellationToken.None);

        _recordedPlan.ShouldBe("plan-1");
        TextOf(result).ShouldContain("The person was asked", Case.Sensitive, "the harness is told what the server said");
        result.IsError.ShouldBe(true);
    }

    [Fact]
    public async Task AnApplyThatWaitsForAnotherRun_IsNotThisRunsToWaitFor()
    {
        _answer = _ => new AssistantToolResult("x", true, RefusedJson);
        _approvals.Setup(a => a.GetAsync("plan-1", 42, It.IsAny<CancellationToken>())).ReturnsAsync(new PlanApprovalDto { PlanId = "plan-1", Status = PlanApprovalStatus.Pending, RunId = Guid.NewGuid() });

        await Calls().CallAsync(_run, "squid_apply_plan", Args(ApplyArguments), null, CancellationToken.None);

        _recordedPlan.ShouldBeNull();
    }

    [Fact]
    public async Task OnceAnApplyWaits_NoFurtherApplyOfTheAttemptRuns_ButItIsRecordedAndAnswered()
    {
        _alreadyWaiting = true;

        var result = await Calls().CallAsync(_run, "squid_apply_plan", Args(ApplyArguments), null, CancellationToken.None);

        _calls.ShouldBeEmpty("the executor was never asked");
        TextOf(result).ShouldBe(AssistantRunToolCalls.ApplyAlreadyWaitingText);
        result.IsError.ShouldBe(true);
        _recordedFinish.Kind.ShouldBe(AssistantEventKinds.ToolFinished);
    }

    [Fact]
    public async Task OnceAnApplyWaits_OtherToolsStillRun()
    {
        _alreadyWaiting = true;

        var result = await Calls().CallAsync(_run, "squid_call_read", Args("{}"), null, CancellationToken.None);

        TextOf(result).ShouldBe("ok");
        _calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AnAttemptThatLostTheRun_RunsNothing_AndIsToldSo()
    {
        _held = false;

        var result = await Calls().CallAsync(_run, "squid_call_read", Args("{}"), null, CancellationToken.None);

        _calls.ShouldBeEmpty();
        TextOf(result).ShouldBe(AssistantRunToolCalls.RunNoLongerHeldText);
        result.IsError.ShouldBe(true);
    }

    [Fact]
    public async Task ARunThatWasLostWhileTheToolRan_ReportsItToo_NotTheToolsAnswer()
    {
        _local.Setup(l => l.FinishToolCallAsync(_run.RunId, 2, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<RunEvent>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        TextOf(await Calls().CallAsync(_run, "squid_call_read", Args("{}"), null, CancellationToken.None)).ShouldBe(AssistantRunToolCalls.RunNoLongerHeldText);
    }

    [Theory]
    [InlineData(typeof(AssistantToolUnknownException))]
    [InlineData(typeof(AssistantToolArgumentsInvalidException))]
    public async Task AToolNamedWronglyOrWithBadArguments_IsAnErrorTheHarnessCanCorrect(Type exception)
    {
        _answer = _ => throw (Exception)(exception == typeof(AssistantToolUnknownException) ? new AssistantToolUnknownException("nope") : new AssistantToolArgumentsInvalidException("squid_call_read", "bad"));

        var result = await Calls().CallAsync(_run, "squid_call_read", Args("{}"), null, CancellationToken.None);

        result.IsError.ShouldBe(true);
        TextOf(result).ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task AToolThatIsNotOnTheAllowlist_IsRefusedWithOneFixedSentence_AndRecorded()
    {
        _answer = _ => throw new AssistantToolNotAllowedException("squid_wipe_everything");

        var result = await Calls().CallAsync(_run, "squid_wipe_everything", Args("{}"), null, CancellationToken.None);

        TextOf(result).ShouldBe(AssistantRunToolCalls.ToolNotAvailableText);
        result.IsError.ShouldBe(true);
        _recordedFinish.ShouldNotBeNull();
    }

    [Fact]
    public async Task TheToolList_IsOnlyWhatTheAllowlistAllows()
    {
        var definitions = new[] { McpToolDefinition.NamedRead("squid_call_read", "Read", "reads"), McpToolDefinition.NamedRead("squid_other_read", "Other", "reads") };
        var listed = new List<Tool> { new() { Name = "squid_call_read" }, new() { Name = "squid_not_in_the_table" }, new() { Name = "squid_other_read" } };

        Calls(definitions).AllowedOf(listed).Select(t => t.Name).ShouldBe(["squid_call_read", "squid_other_read"]);
    }
}
