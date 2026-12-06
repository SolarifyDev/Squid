using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using Squid.Api.Mcp;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.Account;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Enums.Account;
using Xunit;

namespace Squid.E2ETests.Mcp;

/// <summary>
/// High fidelity: the resource type catalogs end to end, driven by the official ModelContextProtocol C# client against the production API host on
/// real Kestrel over a real, isolated Postgres database. An AI agent describes an account type, plans the account with its plain fields written
/// out and only its secret field asked for with <c>{"$secret": "new"}</c>; the person enters the secret and confirms, the plan applies and the
/// stored credentials hold both, the secret never in any answer. A secret written out, a marker in a plain field and an unknown field are
/// refused; a feed type outside the catalog is refused for the agent, while a person's is saved as before with an additive warning (none on the
/// legacy route).
/// </summary>
[Trait("Category", "McpE2E")]
public class McpResourceTypesE2ETests : IClassFixture<KestrelApiHostE2EFixture<McpResourceTypesE2ETests>>, IAsyncLifetime
{
    private const string CurrentProtocol = "2026-07-28";
    private const string Policy = "/api/v2/spaces/agent-policy";
    private const string CreateAccount = "DeploymentAccount_CreateDeploymentAccount";
    private const string CreateFeed = "ExternalFeed_CreateExternalFeed";

    private readonly KestrelApiHostE2EFixture<McpResourceTypesE2ETests> _fixture;
    private readonly DeliveryApi _api;
    private readonly List<string> _answers = [];

    private RoutingCaller _owner;
    private string _agentKey;

    public McpResourceTypesE2ETests(KestrelApiHostE2EFixture<McpResourceTypesE2ETests> fixture)
    {
        _fixture = fixture;
        _api = new DeliveryApi(fixture.Client);
    }

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _agentKey = await CreateAgentKeyAsync(_owner.Jwt);

        var administrator = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null);
        var set = await _api.SendAsync(administrator, Credential.Jwt, null, HttpMethod.Put, Policy, new { spaceId = 1, agentAccess = 1, mediumRiskMode = 1 });

        set.Status.ShouldBe(HttpStatusCode.OK, set.Raw);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // ── Describe → plan → secret → confirm → apply ──────────────────────────

    [Theory]
    [InlineData("AmazonWebServicesAccount", 6, "accessKey", "AKIAE2EEXAMPLE", "secretKey")]
    [InlineData("AzureServicePrincipal", 5, "clientId", "client-e2e", "key")]
    [InlineData("UsernamePassword", 1, "username", "deploy-e2e", "password")]
    public async Task AnAgent_DescribesAnAccountType_PlansItWithAPlainField_AndASecretAskedFor_AndItApplies(string accountType, int value, string plainField, string plainValue, string secretField)
    {
        var secret = $"s-{Guid.NewGuid():N}";
        var name = $"acc-{Guid.NewGuid():N}";
        await using var client = await ConnectAsync();

        var described = Data(await CallAsync(client, McpTools.DescribeResourceType, new JsonObject { ["kind"] = "accounts", ["type"] = accountType }));
        var type = described["types"]!.AsArray().ShouldHaveSingleItem()!;
        var fields = type["fields"]!.AsArray().ToDictionary(f => f!["name"]!.GetValue<string>(), f => f!["secret"]!.GetValue<bool>());

        (described["discriminator"]!.GetValue<string>(), type["value"]!.GetValue<int>()).ShouldBe(("accountType", value));
        (fields[plainField], fields[secretField]).ShouldBe((false, true), "only the real secret is secret");

        var credentials = (JsonObject)type["example"]!["credentials"]!.DeepClone();
        credentials[plainField] = plainValue;
        credentials[secretField] = new JsonObject { ["$secret"] = "new", ["label"] = $"{accountType} secret" };

        var asked = await CallAsync(client, McpTools.PreviewPlan, Plan(CreateAccount, new JsonObject { ["name"] = name, ["accountType"] = value, ["credentials"] = credentials, ["environmentIds"] = new JsonArray() }));
        var needed = Structured(asked)["data"]!["secretsNeeded"]!.AsArray().ShouldHaveSingleItem()!;

        needed["path"]!.GetValue<string>().ShouldBe($"/operations/0/body/credentials/{secretField}");

        (await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"/api/v2/secret-slots/{needed["slotId"]!.GetValue<string>()}/value", new { value = secret })).Status.ShouldBe(HttpStatusCode.OK);

        var applied = await ConfirmAndApplyAsync(client, await CallAsync(client, McpTools.PreviewPlan, (JsonObject)Structured(asked)[McpToolResults.PreviewAgainWithProperty]!.DeepClone()));
        var stored = await StoredCredentialsAsync(name);

        applied["status"]!.GetValue<string>().ShouldBe("Applied", applied.ToJsonString());
        (stored[plainField]!.GetValue<string>(), stored[secretField]!.GetValue<string>()).ShouldBe((plainValue, secret));
        _answers.ShouldAllBe(answer => !answer.Contains(secret), "no tool answer may hold the secret");
    }

    // ── Refusals ────────────────────────────────────────────────────────────

    [Fact]
    public async Task ASecretWrittenOut_AMarkerInAPlainField_AndAnUnknownField_AreRefused_TheUnknownFieldFailingClosed()
    {
        var secret = $"written-{Guid.NewGuid():N}";
        await using var client = await ConnectAsync();

        var written = await CallAsync(client, McpTools.PreviewPlan, Plan(CreateAccount, Aws(new JsonObject { ["accessKey"] = "AKIA", ["secretKey"] = secret })));
        var misplaced = await CallAsync(client, McpTools.PreviewPlan, Plan(CreateAccount, Aws(new JsonObject { ["accessKey"] = new JsonObject { ["$secret"] = "new" }, ["secretKey"] = new JsonObject { ["$secret"] = "new" } })));
        var unknown = await CallAsync(client, McpTools.PreviewPlan, Plan(CreateAccount, Aws(new JsonObject { ["accessKey"] = "AKIA", ["secretKey"] = new JsonObject { ["$secret"] = "generate" }, ["secretKy"] = new JsonObject { ["$secret"] = "generate" } })));
        var unknownWritten = await CallAsync(client, McpTools.PreviewPlan, Plan(CreateAccount, Aws(new JsonObject { ["accessKey"] = "AKIA", ["secretKey"] = new JsonObject { ["$secret"] = "generate" }, ["secretKy"] = "x" })));

        Blocker(written).ShouldBe(("SecretInPlainArgument", "/body/credentials/secretKey"));
        Blocker(misplaced).ShouldBe(("SecretNotAllowed", "/body/credentials/accessKey"));
        Blocker(unknownWritten).ShouldBe(("SecretInPlainArgument", "/body/credentials/secretKy"), "a field the type does not have stays secret: fail closed");
        var deferred = Structured(unknown)["data"]!["operations"]![0]!["deferred"]!.AsArray().ShouldHaveSingleItem()!;

        (deferred["code"]!.GetValue<string>(), deferred["field"]!.GetValue<string>()).ShouldBe(("ValidationFailed", "Credentials[secretKy]"), "an issue of a field holding a marker is checked again, for real, at the apply");
        deferred["message"]!.GetValue<string>().ShouldContain("Did you mean 'secretKey'?");
        _answers.ShouldAllBe(answer => !answer.Contains(secret));
    }

    [Fact]
    public async Task AFeedTypeOutsideTheCatalog_IsRefusedForTheAgent_AndSavedWithAWarningForAPerson_ButNotOnTheLegacyRoute()
    {
        await using var client = await ConnectAsync();
        var feed = new JsonObject { ["name"] = $"feed-{Guid.NewGuid():N}", ["feedType"] = "Nugget Feed", ["feedUri"] = "https://feeds.example/v3/index.json", ["spaceId"] = 1 };

        var byAgent = await CallAsync(client, McpTools.PreviewPlan, Plan(CreateFeed, feed));
        var catalogType = await CallAsync(client, McpTools.PreviewPlan, Plan(CreateFeed, WithType(feed, "NuGet Feed")));
        var byPerson = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/external-feeds", WithType(feed, "Nugget Feed"));
        var legacy = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/external-feeds/create", WithType(feed, "Nugget Feed", "legacy"));

        Blocker(byAgent).ShouldBe(("ValidationFailed", "FeedType"));
        Structured(byAgent)["data"]!["operations"]![0]!["blockers"]![0]!["message"]!.GetValue<string>().ShouldContain("Did you mean 'NuGet Feed'?");
        Structured(catalogType)["applyWith"].ShouldNotBeNull(Text(catalogType));
        byPerson.Status.ShouldBe(HttpStatusCode.Created, byPerson.Raw);
        byPerson.Body!["warnings"]!.AsArray().ShouldHaveSingleItem()!["field"]!.GetValue<string>().ShouldBe("FeedType");
        legacy.Status.ShouldBe(HttpStatusCode.OK, legacy.Raw);
        legacy.Body!.AsObject().ContainsKey("warnings").ShouldBeFalse(legacy.Raw);
    }

    // An agent's type is matched ignoring case and stored as the catalog spells it; a feed made outside the catalog (a person's, an import's) can
    // be sent back by the agent as it is, and is refused only when the agent changes it to something else outside the catalog.
    [Fact]
    public async Task AnAgentsFeedType_IsStoredInTheCatalogsSpelling_AndAFeedOutsideTheCatalog_RoundTrips()
    {
        await using var client = await ConnectAsync();
        var name = $"feed-{Guid.NewGuid():N}";
        var odd = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/external-feeds", new { name, slug = name, feedType = "Proget Universal", feedUri = "https://proget.example", properties = new Dictionary<string, string> { ["Mirror"] = "eu" }, spaceId = 1 });
        var oddId = odd.Data!["externalFeed"]!["id"]!.GetValue<int>();

        var created = await ApplyAsync(client, Plan(CreateFeed, new JsonObject { ["name"] = $"{name}-agent", ["slug"] = $"{name}-agent", ["feedType"] = "nuget feed", ["feedUri"] = "https://feeds.example/v3/index.json", ["spaceId"] = 1 }));
        var sentBack = await ApplyAsync(client, Edit(oddId, $"{name}-renamed", "Proget Universal"));
        var retyped = await CallAsync(client, McpTools.PreviewPlan, Edit(oddId, $"{name}-renamed", "Proget Universl"));

        odd.Status.ShouldBe(HttpStatusCode.Created, odd.Raw);
        odd.Body!["warnings"]!.AsArray().ShouldHaveSingleItem()!["field"]!.GetValue<string>().ShouldBe("FeedType");
        created["status"]!.GetValue<string>().ShouldBe("Applied", created.ToJsonString());
        (await FeedTypeAsync($"{name}-agent")).ShouldBe("NuGet Feed");
        sentBack["status"]!.GetValue<string>().ShouldBe("Applied", sentBack.ToJsonString());
        (await FeedTypeAsync($"{name}-renamed")).ShouldBe("Proget Universal");
        Blocker(retyped).ShouldBe(("ValidationFailed", "FeedType"));
    }

    private static JsonObject Edit(int id, string name, string feedType) => new()
    {
        ["spaceId"] = 1,
        ["operations"] = new JsonArray(new JsonObject { ["ref"] = "op", ["operationId"] = "ExternalFeed_UpdateExternalFeed", ["routeValues"] = new JsonObject { ["id"] = id }, ["body"] = new JsonObject { ["name"] = name, ["slug"] = name, ["feedType"] = feedType, ["feedUri"] = "https://proget.example", ["properties"] = new JsonObject { ["Mirror"] = "eu" }, ["spaceId"] = 1 } })
    };

    private async Task<JsonNode> ApplyAsync(McpClient client, JsonObject plan)
    {
        var preview = await CallAsync(client, McpTools.PreviewPlan, plan);

        return Data(await CallAsync(client, McpTools.ApplyPlan, (JsonObject)Structured(preview)["applyWith"]!.DeepClone()));
    }

    private Task<string> FeedTypeAsync(string name) => _fixture.Run<SquidDbContext, string>(db => db.Set<ExternalFeed>().Where(f => f.Name == name).Select(f => f.FeedType).SingleAsync());

    [Fact]
    public async Task TheCatalogs_AreReadOverRest_AndAnUnknownKindIsNotFound()
    {
        var feeds = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, "/api/v2/resource-types/feeds");
        var one = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, "/api/v2/resource-types/accounts?type=token");
        var unknown = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, "/api/v2/resource-types/targets");

        feeds.Status.ShouldBe(HttpStatusCode.OK, feeds.Raw);
        feeds.Data!["types"]!.AsArray().Select(t => t!["type"]!.GetValue<string>()).ShouldContain("Docker Container Registry");
        one.Data!["types"]!.AsArray().ShouldHaveSingleItem()!["fields"]![0]!["secret"]!.GetValue<bool>().ShouldBeTrue();
        unknown.Status.ShouldBe(HttpStatusCode.NotFound, unknown.Raw);
    }

    // ── Plans ───────────────────────────────────────────────────────────────

    private static JsonObject Aws(JsonObject credentials) => new() { ["name"] = $"aws-{Guid.NewGuid():N}", ["accountType"] = 6, ["credentials"] = credentials, ["environmentIds"] = new JsonArray() };

    private static JsonObject WithType(JsonObject feed, string feedType, string suffix = "person")
    {
        var copy = (JsonObject)feed.DeepClone();
        copy["feedType"] = feedType;
        copy["name"] = $"{feed["name"]}-{suffix}-{feedType.Replace(' ', '-')}";
        copy["slug"] = copy["name"]!.GetValue<string>().ToLowerInvariant();

        return copy;
    }

    private static JsonObject Plan(string operationId, JsonObject body) => new()
    {
        ["spaceId"] = 1,
        ["operations"] = new JsonArray(new JsonObject { ["ref"] = "op", ["operationId"] = operationId, ["body"] = body })
    };

    private async Task<JsonNode> ConfirmAndApplyAsync(McpClient client, CallToolResult plan)
    {
        var applyWith = (JsonObject)Structured(plan)["applyWith"]!.DeepClone();
        var unconfirmed = await CallAsync(client, McpTools.ApplyPlan, applyWith, expectError: true);

        Structured(unconfirmed)["errorKind"]!.GetValue<string>().ShouldBe("ConfirmationRequired", Text(unconfirmed));

        var confirmed = (JsonObject)applyWith.DeepClone();
        confirmed["confirmedPlanId"] = Structured(unconfirmed)["data"]!["planId"]!.GetValue<string>();

        return Data(await CallAsync(client, McpTools.ApplyPlan, confirmed));
    }

    private static (string Code, string Field) Blocker(CallToolResult result)
    {
        var blocker = Structured(result)["data"]!["operations"]![0]!["blockers"]![0]!;

        return (blocker["code"]!.GetValue<string>(), blocker["field"]!.GetValue<string>());
    }

    // ── Calls ───────────────────────────────────────────────────────────────

    private async Task<McpClient> ConnectAsync()
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(_fixture.BaseAddress, McpEndpoint.Path), TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = new Dictionary<string, string> { ["X-API-KEY"] = _agentKey, ["X-Space-Id"] = "1" } });

        return await McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = CurrentProtocol });
    }

    private async Task<CallToolResult> CallAsync(McpClient client, string tool, JsonObject arguments, bool expectError = false)
    {
        var given = JsonSerializer.Deserialize<Dictionary<string, object>>(arguments.ToJsonString());
        var result = await client.CallToolAsync(tool, given);

        _answers.Add(result.StructuredContent?.GetRawText() + Text(result));
        result.IsError.GetValueOrDefault().ShouldBe(expectError, $"{tool}: {Text(result)}");

        return result;
    }

    private static JsonNode Data(CallToolResult result) => Structured(result)["data"]!;

    private static JsonNode Structured(CallToolResult result) => JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!;

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    private async Task<string> CreateAgentKeyAsync(string jwt)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v2/users/me/api-keys") { Content = new StringContent(JsonSerializer.Serialize(new { purpose = $"mcp resource types e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent }), Encoding.UTF8, "application/json") };

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK, raw);

        return JsonNode.Parse(raw)!["data"]!["apiKey"]!.GetValue<string>();
    }

    // The account as stored, read through the provider (which decrypts it), so the test sees exactly what a deployment would use.
    private async Task<JsonObject> StoredCredentialsAsync(string name)
    {
        var id = await _fixture.Run<SquidDbContext, int>(db => db.Set<DeploymentAccount>().Where(a => a.Name == name).Select(a => a.Id).SingleAsync());
        var account = await _fixture.Run<IDeploymentAccountDataProvider, DeploymentAccount>(async accounts => (await accounts.GetAccountsByIdsAsync(new List<int> { id }, CancellationToken.None)).Single());

        return JsonNode.Parse(account.Credentials)!.AsObject();
    }
}
