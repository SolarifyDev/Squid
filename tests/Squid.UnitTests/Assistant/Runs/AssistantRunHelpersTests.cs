using System.Linq;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using Squid.Api.Assistant.Runs;
using Squid.Api.Assistant.Runs.Exceptions;
using Squid.Api.Mcp;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Message.Commands.Assistant;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Assistant.Runs;

public class AssistantRunHelpersTests
{
    [Fact]
    public void ToolResult_WithinTheCap_IsSentAsItIs()
    {
        var text = new string('a', AssistantToolResultLimits.MaxResultChars);

        AssistantToolResultLimits.Cap(text).ShouldBe(text);
        AssistantToolResultLimits.Cap(null).ShouldBeNull();
    }

    [Fact]
    public void ToolResult_OverTheCap_IsCutAndSaysHowMuchWasLeftOut()
    {
        var capped = AssistantToolResultLimits.Cap(new string('a', AssistantToolResultLimits.MaxResultChars + 123));

        capped.ShouldStartWith(new string('a', AssistantToolResultLimits.MaxResultChars));
        capped.ShouldContain("truncated: 123 more characters");
        capped.Length.ShouldBeLessThan(AssistantToolResultLimits.MaxResultChars + 300);
    }

    [Fact]
    public void Preview_IsShort()
    {
        AssistantToolResultLimits.Preview(new string('b', 1000)).Length.ShouldBeLessThanOrEqualTo(AssistantToolResultLimits.PreviewChars + 1);
        AssistantToolResultLimits.Preview("short").ShouldBe("short");
    }

    private static McpTool Tool(McpToolDefinition definition, string schema) => new(definition, null, new Tool { Name = definition.Name, Description = "does a thing", InputSchema = JsonSerializer.SerializeToElement(JsonDocument.Parse(schema).RootElement) });

    [Fact]
    public void ToolsOffered_AreOnlyTheAllowedOnes_WithTheCatalogsDescriptionAndSchema_AndNoSpaceId()
    {
        var read = Tool(McpToolDefinition.NamedRead("squid_call_read", "Read", "reads"), """{"type":"object","properties":{"spaceId":{"type":"integer"},"name":{"type":"string"}},"required":["spaceId","name"]}""");
        var write = Tool(McpToolDefinition.Changes<CreateAssistantConversationCommand>("squid_create_conversation", "Write", "writes"), """{"type":"object","properties":{}}""");

        var offered = AssistantModelTools.From([read, write]);

        offered.Select(t => t.Name).ShouldBe(["squid_call_read"]);
        offered[0].Description.ShouldBe("does a thing");

        var schema = JsonDocument.Parse(offered[0].InputSchemaJson).RootElement;

        schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).ShouldBe(["name"]);
        schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()).ShouldBe(["name"]);
    }

    [Fact]
    public void SystemPrompt_NamesTheSpace_SaysItAppliesOnlyWithApproval_AndAnswersInTheUsersLanguage()
    {
        var prompt = AssistantSystemPrompt.For("Payments Team");

        prompt.ShouldContain("Payments Team");
        prompt.ShouldNotContain(AssistantSystemPrompt.SpacePlaceholder);
        prompt.ShouldContain("needs the person's approval");
        prompt.ShouldContain("only use the tools you are given");
        prompt.ShouldContain("language the person writes in");
    }

    public static IEnumerable<object[]> Failures() =>
    [
        [new ModelUnauthorizedException(401), AssistantRunErrorKind.ModelUnauthorized],
        [new ModelUnreachableException("timed out"), AssistantRunErrorKind.ModelUnreachable],
        [new ModelConnectionLostException("it broke"), AssistantRunErrorKind.ModelUnreachable],
        [new ModelRedirectedException(307), AssistantRunErrorKind.ModelUnavailable],
        [new ModelRateLimitedException(), AssistantRunErrorKind.ModelRateLimited],
        [new ModelResponseInvalidException("bad"), AssistantRunErrorKind.ModelInvalidResponse],
        [new ModelServerErrorException(502), AssistantRunErrorKind.ModelUnavailable],
        [new ModelNotFoundException(), AssistantRunErrorKind.ModelUnavailable],
        [new AssistantRunLimitReachedException("3 model calls"), AssistantRunErrorKind.LimitReached],
        [new AssistantRunToolRefusedException("squid_apply_plan"), AssistantRunErrorKind.ToolRefused],
        [new AssistantRunUnavailableException("it is switched off"), AssistantRunErrorKind.AssistantDisabled],
        [new InvalidOperationException("secret detail"), AssistantRunErrorKind.Internal]
    ];

    [Theory]
    [MemberData(nameof(Failures))]
    public void AFailure_IsNamedByKind_AndSaidInAFixedSentence(Exception failure, AssistantRunErrorKind kind)
    {
        var said = AssistantRunErrors.Of(failure);

        said.Kind.ShouldBe(kind);
        said.Message.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void ALostConnection_IsSaidAsLost_NotAsAnUnreachableHost_AndARedirectAsARedirect()
    {
        AssistantRunErrors.Of(new ModelConnectionLostException("it broke")).Message.ShouldContain("connection to the model was lost");
        AssistantRunErrors.Of(new ModelRedirectedException(302)).Message.ShouldContain("redirected");
        AssistantRunErrors.Of(new ModelUnreachableException("x")).Message.ShouldNotContain("lost");
    }

    [Fact]
    public void AFailure_NeverCarriesTheExceptionsOwnText_OfAModelCallOrAnUnknownError()
    {
        AssistantRunErrors.Of(new InvalidOperationException("secret detail sk-not-real")).Message.ShouldNotContain("secret");
        AssistantRunErrors.Of(new ModelResponseInvalidException("provider body canary-7f")).Message.ShouldNotContain("canary");
    }

    [Theory]
    [InlineData("squid_wait_task", "{\"taskId\":42,\"untilDone\":true}", "{\"id\":\"c1\",\"name\":\"squid_wait_task\",\"taskId\":42}")]
    [InlineData("squid_get_task", "{\"taskId\":42}", "{\"id\":\"c1\",\"name\":\"squid_get_task\"}")]
    [InlineData("squid_wait_task", "{\"taskId\":\"<b>\"}", "{\"id\":\"c1\",\"name\":\"squid_wait_task\"}")]
    [InlineData("squid_wait_task", "{\"taskId\":4.5}", "{\"id\":\"c1\",\"name\":\"squid_wait_task\"}")]
    [InlineData("squid_wait_task", "[1]", "{\"id\":\"c1\",\"name\":\"squid_wait_task\"}")]
    [InlineData("squid_wait_task", "not json", "{\"id\":\"c1\",\"name\":\"squid_wait_task\"}")]
    [InlineData("squid_wait_task", null, "{\"id\":\"c1\",\"name\":\"squid_wait_task\"}")]
    public void AStartedCall_SaysWhichTaskItWaitsFor_AndNothingElseOfItsArguments(string tool, string arguments, string payload)
        => AssistantToolEvents.Started(new ModelToolCall("c1", tool, arguments)).ToJsonString().ShouldBe(payload);

    [Fact]
    public void TheEventKinds_AreOnTheWire_SoTheyArePinned()
    {
        new[] { AssistantEventKinds.RunStarted, AssistantEventKinds.RunResumed, AssistantEventKinds.TextDelta, AssistantEventKinds.ToolStarted, AssistantEventKinds.ToolFinished, AssistantEventKinds.TurnCompleted, AssistantEventKinds.RunFailed, AssistantEventKinds.RunFinished, AssistantEventKinds.ApprovalRequested, AssistantEventKinds.ApprovalDecided }
            .ShouldBe(["run.started", "run.resumed", "text.delta", "tool.started", "tool.finished", "turn.completed", "run.failed", "run.finished", "approval.requested", "approval.decided"]);
    }

    [Fact]
    public void TheStatuses_AreStoredByName_SoTheyArePinned()
    {
        Enum.GetNames<AssistantRunStatus>().ShouldBe(["Queued", "Running", "Cancelling", "Completed", "Failed", "Cancelled", "AwaitingApproval"]);
    }
}
