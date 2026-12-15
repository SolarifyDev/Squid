using Shouldly;
using System.Text.Json.Nodes;
using Squid.Api.Assistant.Exceptions;
using Squid.Api.Mcp;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Xunit;
using static Squid.E2ETests.Assistant.AssistantTestSupport;

namespace Squid.E2ETests.Assistant;

/// <summary>
/// High fidelity: the assistant executor through the production API host over a real Postgres. A user who may view in one space and has a project
/// and an environment there reads them through the MCP tools the assistant is given; a project and an environment in a space the user cannot see
/// are absent, whatever the model names. The apply of a plan runs as the user (a bad token is an answer); a package upload ticket is refused before anything runs.
/// </summary>
[Trait("Category", "AssistantE2E")]
public class AssistantToolExecutorE2ETests : IClassFixture<ApiHostE2EFixture<AssistantToolExecutorE2ETests>>, IAsyncLifetime
{
    private readonly ApiHostE2EFixture<AssistantToolExecutorE2ETests> _fixture;

    private DeliveryWorld _visible;
    private DeliveryWorld _hidden;
    private int _viewerId;

    public AssistantToolExecutorE2ETests(ApiHostE2EFixture<AssistantToolExecutorE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        var hiddenSpace = await SpaceIsolation.CreateSpaceAsync(_fixture);

        _visible = await DeliverySeed.CreateAsync(_fixture, "assistant-visible");
        _hidden = await DeliverySeed.CreateAsync(_fixture, "assistant-hidden", hiddenSpace);
        _viewerId = UserIdOf(await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ListProjects_AnswersTheUsersProject_NotAProjectInASpaceTheyCannotSee()
    {
        var result = await ExecutorOf(_fixture).ExecuteAsync(Call(_viewerId, _visible.SpaceId, McpTools.ListProjects, new { take = 100 }), CancellationToken.None);
        var names = Names(result);

        result.IsError.ShouldBeFalse(result.Text);
        names.ShouldContain("assistant-visible-project");
        names.ShouldNotContain("assistant-hidden-project");
    }

    [Fact]
    public async Task ListProjects_NamingTheHiddenSpaceInTheArguments_StillAnswersTheCallsSpace()
    {
        var result = await ExecutorOf(_fixture).ExecuteAsync(Call(_viewerId, _visible.SpaceId, McpTools.ListProjects, new { spaceId = _hidden.SpaceId, take = 100 }), CancellationToken.None);
        var names = Names(result);

        result.IsError.ShouldBeFalse(result.Text);
        names.ShouldContain("assistant-visible-project");
        names.ShouldNotContain("assistant-hidden-project");
    }

    [Fact]
    public async Task AskingForTheHiddenSpace_IsRefused_NotAnswered()
    {
        var result = await ExecutorOf(_fixture).ExecuteAsync(Call(_viewerId, _hidden.SpaceId, McpTools.ListProjects, new { take = 100 }), CancellationToken.None);

        result.IsError.ShouldBeTrue(result.Text);
        result.Text.ShouldNotContain("assistant-hidden-project");
    }

    [Fact]
    public async Task ListEnvironments_AnswersTheUsersEnvironment_NotOneInAnotherSpace()
    {
        var result = await ExecutorOf(_fixture).ExecuteAsync(Call(_viewerId, _visible.SpaceId, McpTools.ListEnvironments, new { take = 100 }), CancellationToken.None);
        var names = Names(result);

        result.IsError.ShouldBeFalse(result.Text);
        names.ShouldContain("assistant-visible-environment");
        names.ShouldNotContain("assistant-hidden-environment");
    }

    [Fact]
    public async Task APackageUploadTicket_IsRefused_BeforeItRuns()
    {
        var thrown = await Should.ThrowAsync<AssistantToolNotAllowedException>(() => ExecutorOf(_fixture).ExecuteAsync(Call(_viewerId, _visible.SpaceId, McpTools.PreparePackageUpload, new { packageId = "x", version = "1.0.0" }), CancellationToken.None));

        thrown.Tool.ShouldBe(McpTools.PreparePackageUpload);
    }

    [Fact]
    public async Task ApplyPlan_IsRunNow_AndAnInvalidTokenIsAnAnswer_NotARefusalOfTheTool()
    {
        var result = await ExecutorOf(_fixture).ExecuteAsync(Call(_viewerId, _visible.SpaceId, McpTools.ApplyPlan, new { token = "not-a-token", operations = Array.Empty<object>() }), CancellationToken.None);

        result.IsError.ShouldBeTrue(result.Text);
    }

    private static List<string> Names(Squid.Message.Models.Assistant.AssistantToolResult result) => result.StructuredJson == null ? [] : StructuredOf(result)["data"]?["items"]?.AsArray().Select(i => i!["name"]!.GetValue<string>()).ToList() ?? [];
}
