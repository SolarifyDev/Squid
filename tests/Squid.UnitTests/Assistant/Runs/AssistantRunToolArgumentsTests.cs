using System.Linq;
using Squid.Api.Assistant;
using Squid.Api.Assistant.Runs;
using Squid.Api.Mcp;
using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Spaces;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;
using Squid.UnitTests.Services.Assistant.Settings;

namespace Squid.UnitTests.Assistant.Runs;

/// <summary>A tool call whose arguments were not valid JSON is answered with a tool error the model can read, and the tool is never run with the empty arguments that stand in for them.</summary>
public class AssistantRunToolArgumentsTests
{
    [Fact]
    public async Task ACallWithInvalidArguments_IsAnsweredWithAToolError_TheToolDoesNotRun_AndTheModelSeesTheErrorOnItsNextTurn()
    {
        var store = new InMemoryRunStore();
        var settings = new FakeAssistantModelDataProvider();
        var tools = new ScriptedToolExecutor(_ => new AssistantToolResult("ran", false, null));
        var bad = ModelToolArguments.ToCall("c1", "squid_call_read", "{\"a\":1,\"a\":2}");
        var model = new ScriptedModel((turn, _) => turn == 1 ? ScriptedModel.ToolCalls(null, bad) : ScriptedModel.Text("sorry, retrying"));

        store.Messages.Add(ModelMessage.FromUser("go"));
        await settings.SaveAsync(new AssistantModelSettings { Enabled = true, Format = ScriptedModel.Name, Endpoint = "https://m.example", Model = "m", ApiKey = "test-key-not-real", Options = AssistantModelOptionsJson.Serialize(new AssistantModelOptions()) }, CancellationToken.None);

        var space = new Mock<ISpaceDataProvider>();

        space.Setup(s => s.GetByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Space { Id = 7, Name = "Payments" });

        var catalog = new McpToolCatalog(null, null, null, [McpToolDefinition.NamedRead("squid_call_read", "Read", "reads")]);
        var execution = new AssistantRunExecution(store, settings, new ModelClientRegistry([model]), tools, catalog, space.Object, new RunGateKit(settings).Gate, new Mock<IPlanApprovals>().Object);

        await execution.RunAsync(new ClaimedRun(Guid.NewGuid(), Guid.NewGuid(), 1, AssistantRunStatus.Running), CancellationToken.None);

        tools.Calls.ShouldBeEmpty("the tool must not run with arguments that were never valid");
        store.Outcome.ShouldBe(new RunOutcome(AssistantRunStatus.Completed));

        var result = store.Messages.Single(m => m.Role == ModelRole.ToolResult);

        result.IsError.ShouldBeTrue();
        result.Text.ShouldBe(bad.ArgumentsError);
        model.Requests[1].Messages.Last().Text.ShouldContain("not valid JSON");
    }
}
