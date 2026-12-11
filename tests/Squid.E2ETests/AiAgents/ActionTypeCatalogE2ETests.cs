using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Shouldly;
using Squid.Api.OpenApi;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Messaging;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.OpenApi;
using Squid.E2ETests.Routing;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;
using Squid.Message.Requests.Deployments.ActionTypes;
using Xunit;

namespace Squid.E2ETests.AiAgents;

/// <summary>
/// High fidelity: the step-type catalog routes (<c>GET api/v2/action-types</c>, <c>/action-types/{type}</c>) over HTTP through the production API
/// host (API-key and JWT authentication, canonical routes, the whole Mediator pipe with the AI-agent gate) on a TestServer over a real, isolated
/// Postgres database, reading the real descriptors. An AI-agent key reads the catalog in a ReadOnly space (it is server-level, as the agent
/// contract is), filters it, describes one type and gets 404 for a Reserved or unknown one; a person's JWT reads the same; the create and update
/// step operations point at the catalog; the canonical document publishes both routes with their summaries and agent facts.
/// </summary>
[Trait("Category", "AiAgentE2E")]
public class ActionTypeCatalogE2ETests : IClassFixture<ApiHostE2EFixture<ActionTypeCatalogE2ETests>>, IAsyncLifetime
{
    private const string ActionTypes = "/api/v2/action-types";
    private const string Policy = "/api/v2/spaces/agent-policy";

    private readonly ApiHostE2EFixture<ActionTypeCatalogE2ETests> _fixture;

    private RoutingCaller _owner;
    private string _agentKey;
    private DeliveryCaller _administrator;

    public ActionTypeCatalogE2ETests(ApiHostE2EFixture<ActionTypeCatalogE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _agentKey = await CreateAgentKeyAsync(_owner.Jwt);
        _administrator = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null);

        await SetPolicyAsync(2);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task AnAgent_InAReadOnlySpace_ListsTheSupportedTypes_TerseWithEnumNames()
    {
        var list = await SendAsync(null, _agentKey, ActionTypes);
        var items = list.Data!["items"]!.AsArray();
        var types = items.Select(t => t!["type"]!.GetValue<string>()).ToList();
        var script = items.Single(t => t!["type"]!.GetValue<string>() == SpecialVariables.ActionTypes.Script)!.AsObject();

        list.Status.ShouldBe(HttpStatusCode.OK, list.Raw);
        list.Data["totalCount"]!.GetValue<int>().ShouldBe(21);
        types.Count.ShouldBe(21, "the default page (30) holds the whole catalog today");
        types.ShouldNotContain(SpecialVariables.ActionTypes.HttpRequest);
        types.ShouldNotContain(SpecialVariables.ActionTypes.DeployRelease);
        types.ShouldNotContain(SpecialVariables.ActionTypes.DeployIngress);
        script.Select(p => p.Key).ShouldBe(["type", "displayName", "summary", "category", "scope", "targetKinds", "runsOn", "package"]);
        script["category"]!.GetValue<string>().ShouldBe("Script");
        script["targetKinds"]!.AsArray().Select(k => k!.GetValue<string>()).ShouldContain("Ssh");
    }

    [Theory]
    [InlineData("?category=Kubernetes", 8)]
    [InlineData("?targetKind=OpenClaw", 7)]
    [InlineData("?category=Script&targetKind=Ssh", 1)]
    [InlineData("?category=Kubernetes&targetKind=Ssh", 0)]
    public async Task TheFilters_NarrowTheList(string query, int count)
    {
        var list = await SendAsync(null, _agentKey, ActionTypes + query);

        list.Status.ShouldBe(HttpStatusCode.OK, list.Raw);
        list.Data!["items"]!.AsArray().Count.ShouldBe(count, list.Raw);
        list.Data["totalCount"]!.GetValue<int>().ShouldBe(count, list.Raw);
    }

    // A canonical list answers SquidResponse<PagedResult<T>> and takes skip/take like every other one.
    [Fact]
    public async Task TheList_IsPaged_LikeEveryCanonicalList()
    {
        var all = (await SendAsync(null, _agentKey, $"{ActionTypes}?take=500")).Data!["items"]!.AsArray().Select(t => t!["type"]!.GetValue<string>()).ToList();
        var page = await SendAsync(null, _agentKey, $"{ActionTypes}?skip=5&take=5");

        page.Status.ShouldBe(HttpStatusCode.OK, page.Raw);
        page.Data!["totalCount"]!.GetValue<int>().ShouldBe(all.Count);
        page.Data["items"]!.AsArray().Select(t => t!["type"]!.GetValue<string>()).ShouldBe(all.Skip(5).Take(5));
        (await SendAsync(null, _agentKey, $"{ActionTypes}?take=501")).Status.ShouldBe(HttpStatusCode.BadRequest, "take is capped like every PagedRequest");
    }

    [Fact]
    public async Task AnUnknownFilterValue_Is400()
    {
        (await SendAsync(null, _agentKey, $"{ActionTypes}?category=Nope")).Status.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Describe_AnswersTheFullSpec_IgnoringCase()
    {
        var described = await SendAsync(null, _agentKey, $"{ActionTypes}/squid.script");
        var body = described.Data!["properties"]!.AsArray().Single(p => p!["key"]!.GetValue<string>() == SpecialVariables.Action.ScriptBody)!;

        described.Status.ShouldBe(HttpStatusCode.OK, described.Raw);
        described.Data["type"]!.GetValue<string>().ShouldBe(SpecialVariables.ActionTypes.Script);
        described.Data["status"]!.GetValue<string>().ShouldBe("Supported");
        described.Data["example"]![SpecialVariables.Action.ScriptBody].ShouldNotBeNull();
        body["required"]!.GetValue<string>().ShouldBe("Always");
        body.AsObject().ContainsKey("secret").ShouldBeFalse("a default is not written");
    }

    [Theory]
    [InlineData("Squid.HttpRequest")]
    [InlineData("Squid.DeployRelease")]
    [InlineData("Squid.Nope")]
    public async Task Describe_AReservedOrUnknownType_Is404(string type)
    {
        (await SendAsync(null, _agentKey, $"{ActionTypes}/{type}")).Status.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task APersonsJwt_ReadsTheSameCatalog()
    {
        var byJwt = await SendAsync(_owner.Jwt, null, ActionTypes);
        var byAgent = await SendAsync(null, _agentKey, ActionTypes);

        byJwt.Status.ShouldBe(HttpStatusCode.OK, byJwt.Raw);
        byJwt.Data!.ToJsonString().ShouldBe(byAgent.Data!.ToJsonString());
    }

    [Theory]
    [InlineData(ActionTypes)]
    [InlineData(ActionTypes + "/Squid.Script")]
    public async Task WithoutCredentials_TheCatalogIs401(string path)
    {
        (await SendAsync(null, null, path)).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("DeploymentStep_CreateDeploymentStep")]
    [InlineData("DeploymentStep_UpdateDeploymentStep")]
    public async Task TheStepOperations_PointAtTheCatalog(string operationId)
    {
        var described = await SendAsync(null, _agentKey, $"/api/v2/agents/operations/{operationId}");

        described.Status.ShouldBe(HttpStatusCode.OK, described.Raw);
        described.Data!["see"]!.GetValue<string>().ShouldBe(StepTypeHints.DescribeActions);
        (await SendAsync(null, _agentKey, "/api/v2/agents/operations/Environment_UpdateEnvironment")).Data!.AsObject().ContainsKey("see").ShouldBeFalse();
    }

    [Theory]
    [InlineData(ActionTypes, typeof(ListActionTypesRequest))]
    [InlineData(ActionTypes + "/{type}", typeof(GetActionTypeRequest))]
    public async Task TheCanonicalDocument_ShowsTheCatalogRoutes_WithTheirSummaries_AsServerLevelReads(string path, Type message)
    {
        var document = OpenApiHttp.Parse(await OpenApiHttp.ReadDocumentJsonAsync(_fixture, OpenApiDocuments.Canonical)).Document;
        var operation = document.Paths[path].Operations[OperationType.Get];
        var agent = (OpenApiObject)operation.Extensions[AiAgentFilter.Extension];

        operation.Summary.ShouldBe(MessageMetadata.SummaryOf(message));
        ((OpenApiBoolean)agent["allowedWhenReadOnly"]).Value.ShouldBeTrue();
        ((OpenApiBoolean)((OpenApiObject)operation.Extensions[SpaceScopeFilter.Extension])["scoped"]).Value.ShouldBeFalse();
        ((OpenApiArray)operation.Extensions[PermissionsFilter.Extension]).ShouldBeEmpty();
    }

    private async Task SetPolicyAsync(int access)
    {
        // A system administrator is no member of the space, so it names the space in the body instead of X-Space-Id.
        var set = await Send(_administrator.Jwt, null, HttpMethod.Put, Policy, new { spaceId = 1, agentAccess = access, mediumRiskMode = 1 });

        set.Status.ShouldBe(HttpStatusCode.OK, set.Raw);
    }

    private async Task<string> CreateAgentKeyAsync(string jwt)
    {
        var created = await Send(jwt, null, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose = $"action types e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent });

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        return created.Data!["apiKey"]!.GetValue<string>();
    }

    private Task<RoutingAnswer> SendAsync(string jwt, string apiKey, string path) => Send(jwt, apiKey, HttpMethod.Get, path, null, spaceHeader: true);

    private async Task<RoutingAnswer> Send(string jwt, string apiKey, HttpMethod method, string path, object body, bool spaceHeader = false)
    {
        using var request = new HttpRequestMessage(method, path);

        if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (jwt != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        if (apiKey != null) request.Headers.Add("X-API-KEY", apiKey);
        if (spaceHeader) request.Headers.Add("X-Space-Id", "1");

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        return new RoutingAnswer(response.StatusCode, raw, string.IsNullOrEmpty(raw) ? null : JsonNode.Parse(raw), response.Headers);
    }
}
