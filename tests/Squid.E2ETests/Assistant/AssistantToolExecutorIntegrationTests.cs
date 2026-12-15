using Shouldly;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Squid.Api.Assistant.Exceptions;
using Squid.Api.Mcp;
using Squid.Core.Services.Assistant.Identity.Exceptions;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Constants;
using Xunit;
using static Squid.E2ETests.Assistant.AssistantTestSupport;

namespace Squid.E2ETests.Assistant;

/// <summary>
/// Integration (real Postgres, the production API host's container, authorization and Mediator pipe, the real MCP invoker): the assistant executor
/// runs a tool as the user it is for, never as the internal user, on a request of the assistant's origin that is never an interactive session
/// (the agent context the tool answers says who it called as and from which entry). A user who lacks a permission gets the refusal REST gives them,
/// the space's agent policy applies (Disabled refuses, ReadOnly reads), a space the model names in the arguments is overridden by the call's, two users
/// at once never see each other's identity, and the caller's own ambient request is never touched.
/// </summary>
[Trait("Category", "AssistantIntegration")]
public class AssistantToolExecutorIntegrationTests : IClassFixture<ApiHostE2EFixture<AssistantToolExecutorIntegrationTests>>, IAsyncLifetime
{
    private readonly ApiHostE2EFixture<AssistantToolExecutorIntegrationTests> _fixture;

    private int _otherSpaceId;
    private RoutingCaller _administrator;
    private RoutingCaller _viewer;
    private RoutingCaller _secondViewer;
    private RoutingCaller _environmentsOnly;
    private RoutingCaller _bothSpaces;

    public AssistantToolExecutorIntegrationTests(ApiHostE2EFixture<AssistantToolExecutorIntegrationTests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _otherSpaceId = await SpaceIsolation.CreateSpaceAsync(_fixture);
        _administrator = new RoutingCaller((await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null)).Jwt, null);
        _viewer = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1);
        _secondViewer = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1);
        _environmentsOnly = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.EnvironmentManager, [], 1);
        _bothSpaces = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1, _otherSpaceId);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task TheTool_RunsAsTheUser_OnAnAssistantRequest_NotAsTheInternalUser()
    {
        var userId = UserIdOf(_viewer);

        var result = await ExecutorOf(_fixture).ExecuteAsync(Call(userId, 1, McpTools.GetContext), CancellationToken.None);
        var caller = StructuredOf(result)["data"]!["caller"]!;

        result.IsError.ShouldBeFalse(result.Text);
        caller["userId"]!.GetValue<int>().ShouldBe(userId);
        caller["userId"]!.GetValue<int>().ShouldNotBe(CurrentUsers.InternalUser.Id);
        caller["origin"]!.GetValue<string>().ShouldBe("Assistant");
        caller["apiKeyId"].ShouldBeNull("no API key authenticated the call");
        StructuredOf(result)["data"]!["defaultSpaceId"]!.GetValue<int>().ShouldBe(1, "the call's space is the request's space");
    }

    [Fact]
    public async Task AUserWhoLacksAPermission_GetsTheSameRefusalAsOverRest()
    {
        var rest = await _environmentsOnly.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, "/api/v2/projects");

        var result = await ExecutorOf(_fixture).ExecuteAsync(Call(UserIdOf(_environmentsOnly), 1, McpTools.ListProjects), CancellationToken.None);
        var error = StructuredOf(result);

        rest.Status.ShouldBe(HttpStatusCode.Forbidden, rest.Raw);
        result.IsError.ShouldBeTrue(result.Text);
        error["code"]!.GetValue<int>().ShouldBe((int)HttpStatusCode.Forbidden);
        error["errorKind"]?.ToString().ShouldBe(rest.Body!["errorKind"]?.ToString());
    }

    [Fact]
    public async Task AUserWhoIsNoMemberOfTheSpace_IsRefusedIt()
    {
        var rest = await _viewer.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, "/api/v2/projects", spaceId: _otherSpaceId);

        var result = await ExecutorOf(_fixture).ExecuteAsync(Call(UserIdOf(_viewer), _otherSpaceId, McpTools.ListProjects), CancellationToken.None);

        rest.Status.ShouldNotBe(HttpStatusCode.OK, rest.Raw);
        result.IsError.ShouldBeTrue(result.Text);
        StructuredOf(result)["code"]!.GetValue<int>().ShouldBe((int)rest.Status, "the same refusal as the same request over HTTP");
    }

    [Fact]
    public async Task ASpaceWhoseAgentPolicyIsDisabled_RefusesTheAssistantEvenItsReads()
    {
        await SetAgentAccessAsync(_fixture, _administrator, _otherSpaceId, 3);

        var result = await ExecutorOf(_fixture).ExecuteAsync(Call(UserIdOf(_bothSpaces), _otherSpaceId, McpTools.ListEnvironments), CancellationToken.None);

        result.IsError.ShouldBeTrue(result.Text);
        StructuredOf(result)["errorKind"]!.GetValue<string>().ShouldBe("AiAgentAccessDisabled");
    }

    [Fact]
    public async Task ASpaceWhoseAgentPolicyIsReadOnly_StillAnswersReads()
    {
        await SetAgentAccessAsync(_fixture, _administrator, _otherSpaceId, 2);

        var result = await ExecutorOf(_fixture).ExecuteAsync(Call(UserIdOf(_bothSpaces), _otherSpaceId, McpTools.ListEnvironments), CancellationToken.None);

        result.IsError.ShouldBeFalse(result.Text);
    }

    [Fact]
    public async Task ASpaceTheModelNamesInTheArguments_IsOverriddenByTheCalls()
    {
        var userId = UserIdOf(_bothSpaces);

        var inOther = await ExecutorOf(_fixture).ExecuteAsync(Call(userId, 1, McpTools.GetContext, new { spaceId = _otherSpaceId }), CancellationToken.None);
        var inFirst = await ExecutorOf(_fixture).ExecuteAsync(Call(userId, _otherSpaceId, McpTools.GetContext, new { SpaceId = 1 }), CancellationToken.None);

        StructuredOf(inOther)["data"]!["defaultSpaceId"]!.GetValue<int>().ShouldBe(1);
        StructuredOf(inFirst)["data"]!["defaultSpaceId"]!.GetValue<int>().ShouldBe(_otherSpaceId);
    }

    [Fact]
    public async Task TwoUsersAtOnce_NeverSeeEachOthersIdentity()
    {
        var first = UserIdOf(_viewer);
        var second = UserIdOf(_secondViewer);
        var executor = ExecutorOf(_fixture);

        var calls = Enumerable.Range(0, 24).Select(i => executor.ExecuteAsync(Call(i % 2 == 0 ? first : second, 1, McpTools.GetContext), CancellationToken.None)).ToList();
        var results = await Task.WhenAll(calls);

        for (var i = 0; i < results.Length; i++)
        {
            results[i].IsError.ShouldBeFalse(results[i].Text);
            StructuredOf(results[i])["data"]!["caller"]!["userId"]!.GetValue<int>().ShouldBe(i % 2 == 0 ? first : second);
        }
    }

    [Fact]
    public async Task TheCallersOwnRequest_IsNotSeenInside_AndIsTheSameAfter()
    {
        var accessor = AccessorOf(_fixture);
        var outer = new DefaultHttpContext();

        accessor.HttpContext = outer;

        var result = await ExecutorOf(_fixture).ExecuteAsync(Call(UserIdOf(_viewer), 1, McpTools.GetContext), CancellationToken.None);

        StructuredOf(result)["data"]!["caller"]!["origin"]!.GetValue<string>().ShouldBe("Assistant");
        accessor.HttpContext.ShouldBeSameAs(outer);

        accessor.HttpContext = null;
    }

    [Fact]
    public async Task WithNoRequestOutside_NoneIsLeftBehind()
    {
        var accessor = AccessorOf(_fixture);

        accessor.HttpContext = null;

        await ExecutorOf(_fixture).ExecuteAsync(Call(UserIdOf(_viewer), 1, McpTools.GetContext), CancellationToken.None);

        accessor.HttpContext.ShouldBeNull();
    }

    [Fact]
    public async Task ADisabledUser_IsRefused_AndNothingRuns()
    {
        var disabled = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1);
        var userId = UserIdOf(disabled);

        await ScalarAsync(_fixture, $"UPDATE user_account SET is_disabled = true WHERE id = {userId} RETURNING id::text");

        await Should.ThrowAsync<AssistantUserDisabledException>(() => ExecutorOf(_fixture).ExecuteAsync(Call(userId, 1, McpTools.GetContext), CancellationToken.None));
    }

    [Fact]
    public async Task AUserWhoDoesNotExist_IsRefused_NeverTheInternalUser()
    {
        await Should.ThrowAsync<AssistantUserNotFoundException>(() => ExecutorOf(_fixture).ExecuteAsync(Call(987654, 1, McpTools.GetContext), CancellationToken.None));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task AnIdThatIsNotAUser_IsRefused(int userId)
    {
        await Should.ThrowAsync<AssistantUserIdInvalidException>(() => ExecutorOf(_fixture).ExecuteAsync(Call(userId, 1, McpTools.GetContext), CancellationToken.None));
    }

    [Fact]
    public async Task TheInternalUser_IsRefused_ItIsNotAPerson()
    {
        var thrown = await Should.ThrowAsync<Exception>(() => ExecutorOf(_fixture).ExecuteAsync(Call(CurrentUsers.InternalUser.Id, 1, McpTools.GetContext), CancellationToken.None));

        (thrown is AssistantUserNotAPersonException or AssistantUserNotFoundException).ShouldBeTrue(thrown.GetType().Name);
    }

    [Fact]
    public async Task AToolThatChangesState_IsRefused_BeforeAnythingRuns()
    {
        await Should.ThrowAsync<AssistantToolNotAllowedException>(() => ExecutorOf(_fixture).ExecuteAsync(Call(UserIdOf(_viewer), 1, McpTools.ApplyPlan, new { token = "x", operations = Array.Empty<object>() }), CancellationToken.None));
    }
}
