using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using Squid.Api.Mcp;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;
using Xunit;

namespace Squid.E2ETests.Mcp;

/// <summary>
/// High fidelity: the built-in MCP endpoint driven by the official ModelContextProtocol C# client (Streamable HTTP) against the production API
/// host on real Kestrel bound to a free loopback port, over a real, isolated Postgres database: API-key (header and bearer) and JWT
/// authentication, the MCP SDK, the tool invoker and the whole Mediator pipe with the AI-agent gate. Lists the tools, calls every read tool
/// as a person's User key and as an AI-agent key (both are agent calls through /mcp), and checks the refusals an agent must recover from
/// (permission, a Disabled space, an unknown operation, a change sent as a read), both protocol eras, the 401 challenge, Origin rejection
/// and the 405s of a stateless endpoint.
/// </summary>
[Trait("Category", "McpE2E")]
public class McpEndpointE2ETests : IClassFixture<KestrelApiHostE2EFixture<McpEndpointE2ETests>>, IAsyncLifetime
{
    private const string CurrentProtocol = "2026-07-28";
    private const string InitializeProtocol = "2025-11-25";
    private const string Policy = "/api/v2/spaces/agent-policy";

    private readonly KestrelApiHostE2EFixture<McpEndpointE2ETests> _fixture;
    private readonly DeliveryApi _api;

    private RoutingCaller _owner;
    private string _agentKey;
    private DeliveryCaller _administrator;
    private DeliveryCaller _environmentManager;
    private DeliveryWorld _world;

    public McpEndpointE2ETests(KestrelApiHostE2EFixture<McpEndpointE2ETests> fixture)
    {
        _fixture = fixture;
        _api = new DeliveryApi(fixture.Client);
    }

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _agentKey = await CreateAgentKeyAsync(_owner.Jwt);
        _administrator = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null);
        _environmentManager = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.EnvironmentManager, 1);
        _world = await DeliverySeed.CreateAsync(_fixture, $"mcp-{Guid.NewGuid():N}");

        await SetPolicyAsync(1);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // ── Tools ───────────────────────────────────────────────────────────────

    // Reads and plan previews are read-only; the apply of a plan is the one tool that changes state (destructive, reaches targets, idempotent by its key).
    [Fact]
    public async Task TheToolList_IsTheTable_WithTitlesSchemasAndTheAnnotationsOfWhatEachSends()
    {
        await using var client = await ConnectAsync(ApiKeyHeaders(_agentKey));

        var tools = await client.ListToolsAsync();

        tools.Select(t => t.Name).ShouldBe(McpTools.All.Select(t => t.Name), ignoreOrder: true);

        foreach (var tool in tools.Select(t => t.ProtocolTool))
        {
            var applies = tool.Name == McpTools.ApplyPlan;
            var reads = !applies && tool.Name is not (McpTools.PreparePackageUpload or McpTools.PrepareAppUpload);

            tool.Title.ShouldNotBeNullOrWhiteSpace(tool.Name);
            tool.InputSchema.GetProperty("type").GetString().ShouldBe("object", tool.Name);
            tool.Annotations!.ReadOnlyHint.ShouldBe(reads, tool.Name);
            tool.Annotations.DestructiveHint.ShouldBe(applies, tool.Name);
            tool.Annotations.IdempotentHint.ShouldBe(true, tool.Name);
            tool.Annotations.OpenWorldHint.ShouldBe(applies, tool.Name);
        }
    }

    [Fact]
    public async Task GetContext_ThroughMcp_IsAnAgentCall_AsTheKeysUser_EvenWithAUserKey()
    {
        await using var client = await ConnectAsync(ApiKeyHeaders(_owner.ApiKey));

        var data = Data(await CallAsync(client, McpTools.GetContext));

        data["agentContractVersion"]!.GetValue<int>().ShouldBe(6, "the contract that added the upload to an app");
        data["caller"]!["origin"]!.GetValue<string>().ShouldBe("Mcp");
        data["caller"]!["apiKeyKind"]!.GetValue<string>().ShouldBe(nameof(ApiKeyKind.User));
        data["defaultSpaceId"]!.GetValue<int>().ShouldBe(1);
        data["spaces"]!.AsArray().Single(s => s!["id"]!.GetValue<int>() == 1)!["policy"]!["agentAccess"]!.GetValue<string>().ShouldBe("Enabled", "enums come back as names");
    }

    [Fact]
    public async Task TheSameKey_OnRest_IsNoAgentCall()
    {
        var rest = await _owner.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Get, "/api/v2/agents/context");

        rest.Status.ShouldBe(HttpStatusCode.OK, rest.Raw);
        rest.Data!["caller"]!["origin"]!.GetValue<int>().ShouldBe(0);
    }

    [Fact]
    public async Task SearchAndDescribe_FindAReadAndSayHowToCallIt()
    {
        await using var client = await ConnectAsync(ApiKeyHeaders(_agentKey));

        var hits = Data(await CallAsync(client, McpTools.SearchOperations, new { query = "list environments", kind = "read" }))["items"]!.AsArray();
        var hit = hits.First(h => h!["operationId"]!.GetValue<string>() == "Environment_ListEnvironments")!;

        hits.Count.ShouldBeLessThanOrEqualTo(20);
        hit["how"]!.GetValue<string>().ShouldBe("call_read");
        hit["kind"]!.GetValue<string>().ShouldBe("read");

        var description = Data(await CallAsync(client, McpTools.DescribeOperation, new { operationId = "Environment_ListEnvironments" }));

        description["operation"]!["operationId"]!.GetValue<string>().ShouldBe("Environment_ListEnvironments");
        description["inputLocation"]!.GetValue<string>().ShouldBe("query");
    }

    [Fact]
    public async Task TheCuratedReads_AndCallRead_ReadTheSpace()
    {
        await using var client = await ConnectAsync(ApiKeyHeaders(_agentKey));

        Data(await CallAsync(client, McpTools.ListProjects, new { keyword = "mcp-" }))["items"]!.AsArray().Select(p => p!["id"]!.GetValue<int>()).ShouldContain(_world.ProjectId);
        Data(await CallAsync(client, McpTools.ListEnvironments, new { take = 500 }))["items"]!.AsArray().Select(e => e!["id"]!.GetValue<int>()).ShouldContain(_world.EnvironmentId);
        Data(await CallAsync(client, McpTools.ListTargets))["items"].ShouldNotBeNull();
        Data(await CallAsync(client, McpTools.CallRead, new { operationId = "Environment_GetEnvironment", routeValues = new { id = _world.EnvironmentId } }))["id"]!.GetValue<int>().ShouldBe(_world.EnvironmentId);
    }

    [Fact]
    public async Task GetTaskAndItsLog_FollowADeployment()
    {
        var taskId = await DeployAsync();

        await using var client = await ConnectAsync(ApiKeyHeaders(_agentKey));

        Data(await CallAsync(client, McpTools.GetTask, new { taskId }))["id"]!.GetValue<int>().ShouldBe(taskId);
        Data(await CallAsync(client, McpTools.GetTaskLog, new { taskId }))["items"].ShouldNotBeNull();
    }

    // The step-type catalog is server-level: an agent reads it in a ReadOnly space, enums as names, defaults left out, Reserved types hidden.
    [Fact]
    public async Task TheStepTypeTools_ListAndDescribeTypes_InAReadOnlySpace()
    {
        await SetPolicyAsync(2);

        try
        {
            await using var client = await ConnectAsync(ApiKeyHeaders(_agentKey));

            var kubernetesPage = Data(await CallAsync(client, McpTools.ListStepTypes, new { category = "Kubernetes", targetKind = "KubernetesAgent" }));
            var kubernetes = kubernetesPage["items"]!.AsArray();
            var all = Data(await CallAsync(client, McpTools.ListStepTypes, new { }));
            var script = Data(await CallAsync(client, McpTools.DescribeStepType, new { type = "Squid.Script" }));
            var reserved = Error(await CallAsync(client, McpTools.DescribeStepType, new { type = "Squid.HttpRequest" }, expectError: true));
            var containers = Data(await CallAsync(client, McpTools.DescribeStepType, new { type = "Squid.KubernetesDeployContainers" }));
            var containersSchema = containers["properties"]!.AsArray().Single(p => p!["key"]!.GetValue<string>() == "Squid.Action.KubernetesContainers.Containers")!["jsonSchema"]!;

            kubernetes.Count.ShouldBe(8);
            kubernetesPage["totalCount"]!.GetValue<int>().ShouldBe(8);
            all["items"]!.AsArray().Count.ShouldBe(all["totalCount"]!.GetValue<int>(), "the tool's default take lists the whole catalog");
            kubernetes.ShouldAllBe(t => t!["category"]!.GetValue<string>() == "Kubernetes");
            kubernetes[0]!.AsObject().ContainsKey("properties").ShouldBeFalse("a list line has no properties");

            var scriptProperties = script["properties"]!.AsArray().ToDictionary(p => p!["key"]!.GetValue<string>(), p => p!.AsObject());
            var scriptSource = scriptProperties[SpecialVariables.Action.ScriptSource];
            scriptSource["default"]!.GetValue<string>().ShouldBe(SpecialVariables.ScriptSources.Inline);
            scriptSource.ContainsKey("required").ShouldBeFalse("the default requirement is omitted");
            scriptProperties[SpecialVariables.Action.ScriptSyntax].ContainsKey("required").ShouldBeFalse("script syntax is optional");

            foreach (var (key, source) in new[]
            {
                (SpecialVariables.Action.ScriptBody, SpecialVariables.ScriptSources.Inline),
                (SpecialVariables.Action.GitRepositoryUrl, SpecialVariables.ScriptSources.GitRepository),
                (SpecialVariables.Action.ScriptPath, SpecialVariables.ScriptSources.GitRepository),
                (SpecialVariables.Action.PackageFeedId, SpecialVariables.ScriptSources.Package),
                (SpecialVariables.Action.PackageId, SpecialVariables.ScriptSources.Package),
                (SpecialVariables.Action.ScriptFileName, SpecialVariables.ScriptSources.Package)
            })
            {
                var property = scriptProperties[key];
                (property["required"]?.GetValue<string>()).ShouldBe("When", key);
                (property["requiredWhen"]?.GetValue<string>()).ShouldBe($"{SpecialVariables.Action.ScriptSource}={source}", key);
            }

            script["example"].ShouldNotBeNull();
            script["commonProperties"]!.AsArray().Single(p => p!["key"]!.GetValue<string>() == "Squid.Action.TargetRoles")!["location"]!.GetValue<string>().ShouldBe("StepProperty");
            script["commonProperties"]!.AsArray().Single(p => p!["key"]!.GetValue<string>() == "startTrigger")!["location"]!.GetValue<string>().ShouldBe("StepField");
            reserved["code"]!.GetValue<int>().ShouldBe(404);
            containersSchema["type"]!.GetValue<string>().ShouldBe("array");
            containersSchema["items"]!["properties"]!["Ports"]!["items"]!["properties"]!["value"]!["type"]!.GetValue<string>().ShouldBe("string");
            containersSchema["items"]!["additionalProperties"]!.GetValue<bool>().ShouldBeFalse();
            scriptProperties.Values.ShouldAllBe(p => !p.ContainsKey("jsonSchema"), "only Json and Yaml properties carry a schema");
        }
        finally
        {
            await SetPolicyAsync(1);
        }
    }

    // A later operation of a plan refers to an earlier one's result by a JSON pointer into its data: the description shows where each id is.
    [Fact]
    public async Task DescribingTheCreateProjectOperation_ShowsItsDataSchema_WithTheDeploymentProcessId()
    {
        await using var client = await ConnectAsync(ApiKeyHeaders(_agentKey));

        var data = Data(await CallAsync(client, McpTools.DescribeOperation, new { operationId = "Project_CreateProject" }))["dataSchema"]!;

        data["properties"]!["id"].ShouldNotBeNull(data.ToJsonString());
        data["properties"]!["deploymentProcessId"].ShouldNotBeNull(data.ToJsonString());
    }

    [Fact]
    public async Task DescribingTheCreateStepOperation_PointsAtTheStepTypeTools()
    {
        await using var client = await ConnectAsync(ApiKeyHeaders(_agentKey));

        var see = Data(await CallAsync(client, McpTools.DescribeOperation, new { operationId = "DeploymentStep_CreateDeploymentStep" }))["see"]!.GetValue<string>();

        see.ShouldContain(McpTools.ListStepTypes);
        see.ShouldContain(McpTools.DescribeStepType);
    }

    // ── Refusals ────────────────────────────────────────────────────────────

    [Fact]
    public async Task AMissingPermission_IsAToolError_NamingIt()
    {
        await using var client = await ConnectAsync(ApiKeyHeaders(_environmentManager.ApiKey));

        var error = Error(await CallAsync(client, McpTools.ListProjects, expectError: true));

        error["code"]!.GetValue<int>().ShouldBe(403);
        error["missingPermission"]!.GetValue<string>().ShouldBe("ProjectView");
        error["nextStep"]!.GetValue<string>().ShouldContain("ProjectView");
    }

    [Fact]
    public async Task ADisabledSpace_RefusesEveryRead_WithTheGatesKind()
    {
        await SetPolicyAsync(3);

        try
        {
            await using var client = await ConnectAsync(ApiKeyHeaders(_owner.ApiKey));

            Error(await CallAsync(client, McpTools.ListEnvironments, expectError: true))["errorKind"]!.GetValue<string>().ShouldBe("AiAgentAccessDisabled");
        }
        finally
        {
            await SetPolicyAsync(1);
        }
    }

    [Fact]
    public async Task ASpaceIdArgument_NamingASpaceTheCallerIsNoMemberOf_IsRefused()
    {
        await using var client = await ConnectAsync(ApiKeyHeaders(_agentKey));

        Error(await CallAsync(client, McpTools.ListEnvironments, new { spaceId = 999_999 }, expectError: true))["code"]!.GetValue<int>().ShouldBe(403);
    }

    [Fact]
    public async Task AnUnknownOperation_AndAChange_AreToolErrors_ThatSendNothing()
    {
        await using var client = await ConnectAsync(ApiKeyHeaders(_agentKey));

        Error(await CallAsync(client, McpTools.CallRead, new { operationId = "Nope_Nothing" }, expectError: true))["errorKind"]!.GetValue<string>().ShouldBe("UnknownOperation");
        Error(await CallAsync(client, McpTools.CallRead, new { operationId = "Environment_UpdateEnvironment", routeValues = new { id = _world.EnvironmentId }, query = new { name = "renamed" } }, expectError: true))["errorKind"]!.GetValue<string>().ShouldBe("OperationChangesState");

        var environment = await _api.GetAsync(_administrator, $"/api/v2/environments/{_world.EnvironmentId}");

        environment.Data!["name"]!.GetValue<string>().ShouldNotBe("renamed");
    }

    // ── Transport and authentication ────────────────────────────────────────

    [Theory]
    [InlineData(CurrentProtocol)]
    [InlineData(InitializeProtocol)]
    public async Task BothProtocolEras_ListAndCallTools(string protocolVersion)
    {
        await using var client = await ConnectAsync(ApiKeyHeaders(_agentKey), protocolVersion);

        client.NegotiatedProtocolVersion.ShouldBe(protocolVersion);
        client.SessionId.ShouldBeNull("the endpoint is stateless");
        (await client.ListToolsAsync()).Count.ShouldBe(McpTools.All.Count);
        Data(await CallAsync(client, McpTools.GetContext))["caller"]!["origin"]!.GetValue<string>().ShouldBe("Mcp");
    }

    [Fact]
    public async Task AnApiKey_SentAsABearerToken_Works()
    {
        await using var client = await ConnectAsync(new Dictionary<string, string> { ["Authorization"] = $"Bearer {_agentKey}", ["X-Space-Id"] = "1" });

        Data(await CallAsync(client, McpTools.GetContext))["caller"]!["apiKeyKind"]!.GetValue<string>().ShouldBe(nameof(ApiKeyKind.AiAgent));
    }

    [Fact]
    public async Task AJwt_ThroughMcp_IsAnAgentCall_Too()
    {
        await using var client = await ConnectAsync(new Dictionary<string, string> { ["Authorization"] = $"Bearer {_owner.Jwt}", ["X-Space-Id"] = "1" });

        Data(await CallAsync(client, McpTools.GetContext))["caller"]!["origin"]!.GetValue<string>().ShouldBe("Mcp");
    }

    [Fact]
    public async Task WithoutCredentials_TheEndpointIs401_WithTheChallenge()
    {
        using var response = await PostRawAsync(null, null);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ShouldNotBeEmpty();
        await Should.ThrowAsync<Exception>(() => ConnectAsync(new Dictionary<string, string>()));
    }

    [Fact]
    public async Task AnOriginTheCorsPolicyDoesNotAllow_Is403_AnAllowedOneIsServed()
    {
        using var refused = await PostRawAsync(_agentKey, "https://evil.example");
        using var allowed = await PostRawAsync(_agentKey, KestrelApiHostE2EFixture<McpEndpointE2ETests>.AllowedOrigin);
        using var none = await PostRawAsync(_agentKey, null);

        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        allowed.StatusCode.ShouldBe(HttpStatusCode.OK, await allowed.Content.ReadAsStringAsync());
        none.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // The SDK (2.4.0) refuses a session id in stateless mode rather than ignoring it, so an old client that holds one learns to drop it; no id is ever issued.
    [Fact]
    public async Task NoSessionIsIssued_AndASessionIdFromAnOldClient_IsRefused()
    {
        using var fresh = await PostRawAsync(_agentKey, null);
        using var withSession = await PostRawAsync(_agentKey, null, sessionId: "an-old-session");

        fresh.StatusCode.ShouldBe(HttpStatusCode.OK, await fresh.Content.ReadAsStringAsync());
        fresh.Headers.Contains("Mcp-Session-Id").ShouldBeFalse();
        withSession.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await withSession.Content.ReadAsStringAsync()).ShouldContain("not supported in stateless mode");
        withSession.Headers.Contains("Mcp-Session-Id").ShouldBeFalse();
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("DELETE")]
    public async Task GetAndDelete_Are405(string method)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), McpEndpoint.Path);

        request.Headers.Add("X-API-KEY", _agentKey);

        using var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
        response.Content.Headers.Allow.ShouldBe(["POST"]);
    }

    [Fact]
    public void TheHostedTransport_IsStateless()
    {
        _fixture.Services.GetRequiredService<IOptions<HttpServerTransportOptions>>().Value.SessionMode.ShouldBe(HttpServerSessionMode.Stateless);
    }

    // ── Calls ───────────────────────────────────────────────────────────────

    private async Task<McpClient> ConnectAsync(Dictionary<string, string> headers, string protocolVersion = CurrentProtocol)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(_fixture.BaseAddress, McpEndpoint.Path), TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = headers });

        return await McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = protocolVersion });
    }

    private static Dictionary<string, string> ApiKeyHeaders(string apiKey) => new() { ["X-API-KEY"] = apiKey, ["X-Space-Id"] = "1" };

    private static async Task<CallToolResult> CallAsync(McpClient client, string tool, object arguments = null, bool expectError = false)
    {
        var given = arguments == null ? null : JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(arguments));
        var result = await client.CallToolAsync(tool, given);

        result.IsError.GetValueOrDefault().ShouldBe(expectError, $"{tool}: {Text(result)}");

        return result;
    }

    private static JsonNode Data(CallToolResult result) => Structured(result)["data"]!;

    private static JsonNode Error(CallToolResult result) => Structured(result);

    private static JsonNode Structured(CallToolResult result) => JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!;

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    // An initialize request (protocol 2025-11-25), answered on its own POST by the stateless endpoint.
    private async Task<HttpResponseMessage> PostRawAsync(string apiKey, string origin, string sessionId = null)
    {
        var body = new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { protocolVersion = InitializeProtocol, capabilities = new { }, clientInfo = new { name = "squid-e2e", version = "1.0.0" } } };
        var request = new HttpRequestMessage(HttpMethod.Post, McpEndpoint.Path) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        if (apiKey != null) request.Headers.Add("X-API-KEY", apiKey);
        if (origin != null) request.Headers.Add("Origin", origin);
        if (sessionId != null) request.Headers.Add("Mcp-Session-Id", sessionId);

        return await _fixture.Client.SendAsync(request);
    }

    private async Task<int> DeployAsync()
    {
        var release = await _api.PostAsync(_administrator, "/api/v2/releases", new { version = $"1.0.{Random.Shared.Next(1, 100000)}", projectId = _world.ProjectId, channelId = _world.ChannelId });
        var created = await _api.PostAsync(_administrator, "/api/v2/deployments", new { releaseId = release.Data!["id"]!.GetValue<int>(), environmentId = _world.EnvironmentId });

        return created.Data?["taskId"]?.GetValue<int>() ?? throw new InvalidOperationException($"deployment was not created: {created.Raw}");
    }

    private async Task SetPolicyAsync(int access)
    {
        // A system administrator is no member of the space, so it names the space in the body instead of X-Space-Id.
        var set = await _api.SendAsync(_administrator, Credential.Jwt, null, HttpMethod.Put, Policy, new { spaceId = 1, agentAccess = access, mediumRiskMode = 1 });

        set.Status.ShouldBe(HttpStatusCode.OK, set.Raw);
    }

    private async Task<string> CreateAgentKeyAsync(string jwt)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v2/users/me/api-keys") { Content = new StringContent(JsonSerializer.Serialize(new { purpose = $"mcp e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent }), Encoding.UTF8, "application/json") };

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK, raw);

        return JsonNode.Parse(raw)!["data"]!["apiKey"]!.GetValue<string>();
    }
}
