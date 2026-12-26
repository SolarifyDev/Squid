using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Shouldly;
using Squid.Api.OpenApi;
using Squid.Api.Plans;
using Squid.Api.Routing;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.AiAgents.Contract;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Messaging;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.OpenApi;
using Squid.E2ETests.Routing;
using Squid.Message.Enums.Account;
using Squid.Message.Models.AiAgents;
using Squid.Message.Requests.AiAgents;
using Xunit;

namespace Squid.E2ETests.AiAgents;

/// <summary>
/// High fidelity: the agent contract routes (<c>GET api/v2/agents/context</c>, <c>/operations</c>, <c>/operations/{operationId}</c>) over HTTP
/// through the production API host (API-key and JWT authentication, canonical routes, the whole Mediator pipe with the AI-agent gate) on a
/// TestServer over a real, isolated Postgres database, with the real canonical route table and OpenAPI document. An AI-agent key created through
/// <c>POST api/v2/users/me/api-keys</c> reads its context, searches (filtered by its owner's role) and describes operations, in a ReadOnly and a
/// Disabled space alike; a person's JWT and User key read the same. Every cataloged operation is checked against the published canonical
/// document field by field, its body schema included, so the two cannot drift.
/// </summary>
[Trait("Category", "AiAgentE2E")]
public class AgentContractE2ETests : IClassFixture<ApiHostE2EFixture<AgentContractE2ETests>>, IAsyncLifetime
{
    private const string Context = "/api/v2/agents/context";
    private const string Operations = "/api/v2/agents/operations";
    private const string Policy = "/api/v2/spaces/agent-policy";

    private readonly ApiHostE2EFixture<AgentContractE2ETests> _fixture;

    private RoutingCaller _owner;
    private string _ownersAgentKey;
    private string _deployersAgentKey;
    private DeliveryCaller _administrator;

    public AgentContractE2ETests(ApiHostE2EFixture<AgentContractE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _ownersAgentKey = await CreateAgentKeyAsync(_owner.Jwt);
        _deployersAgentKey = await CreateAgentKeyAsync((await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectDeployer, [], 1)).Jwt);
        _administrator = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null);

        await SetPolicyAsync(1, 1);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // ── Context ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task AnAgentsContext_NamesItsKeyAndItsSpaceWithThePolicy()
    {
        await SetPolicyAsync(2, 2);

        var context = await SendAsync(null, _ownersAgentKey, Context);

        context.Status.ShouldBe(HttpStatusCode.OK, context.Raw);
        context.Data!["agentContractVersion"]!.GetValue<int>().ShouldBe(5);
        context.Data["serverVersion"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
        context.Data["caller"]!["apiKeyKind"]!.GetValue<int>().ShouldBe((int)ApiKeyKind.AiAgent);
        context.Data["caller"]!["origin"]!.GetValue<int>().ShouldBe(1);
        context.Data["defaultSpaceId"]!.GetValue<int>().ShouldBe(1);

        var space = context.Data["spaces"]!.AsArray().Single(s => s!["id"]!.GetValue<int>() == 1)!;

        space["policy"]!["agentAccess"]!.GetValue<int>().ShouldBe(2);
        space["policy"]!["mediumRiskMode"]!.GetValue<int>().ShouldBe(2);
    }

    [Fact]
    public async Task APersonsJwtAndUserKey_ReadTheSameContract_AsNoAgent()
    {
        var byJwt = await SendAsync(_owner.Jwt, null, Context);
        var byUserKey = await SendAsync(null, _owner.ApiKey, Context);

        byJwt.Status.ShouldBe(HttpStatusCode.OK, byJwt.Raw);
        byJwt.Data!["caller"]!["origin"]!.GetValue<int>().ShouldBe(0);
        byJwt.Data["caller"]!["apiKeyId"].ShouldBeNull();
        byUserKey.Data!["caller"]!["apiKeyKind"]!.GetValue<int>().ShouldBe((int)ApiKeyKind.User);
        byUserKey.Data["spaces"]!.ToJsonString().ShouldBe(byJwt.Data["spaces"]!.ToJsonString());
    }

    [Theory]
    [InlineData(Context)]
    [InlineData(Operations)]
    [InlineData(Operations + "/Environment_UpdateEnvironment")]
    public async Task WithoutCredentials_TheContractIs401(string path)
    {
        (await SendAsync(null, null, path)).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // ── Search ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheSearch_FindsOperationsByText_WithTheirSummaryRiskAndAgentFacts()
    {
        var page = await SendAsync(null, _ownersAgentKey, $"{Operations}?query=update%20environment&take=5");

        page.Status.ShouldBe(HttpStatusCode.OK, page.Raw);

        var first = page.Data!["items"]![0]!;

        first["operationId"]!.GetValue<string>().ShouldBe("Environment_UpdateEnvironment", page.Raw);
        first["summary"]!.GetValue<string>().ShouldBe("Update an environment.");
        first["httpMethod"]!.GetValue<string>().ShouldBe("PUT");
        first["path"]!.GetValue<string>().ShouldBe("/api/v2/environments/{id}");
        first["kind"]!.GetValue<string>().ShouldBe("change");
        first["how"]!.GetValue<string>().ShouldBe("preview_plan");
        first["risk"]!.GetValue<int>().ShouldBe(2);
        first["agent"]!["planRequired"]!.GetValue<string>().ShouldBe(AiAgentFilter.PlanBySpacePolicy);
        page.Data["items"]!.AsArray().Count.ShouldBeLessThanOrEqualTo(5);
    }

    [Fact]
    public async Task TheSearch_NeverOffersWhatAnAgentCannotSend()
    {
        var everything = await AllHitsAsync(_ownersAgentKey, "any");
        var catalog = Catalog().Operations.ToDictionary(o => o.Operation.OperationId);

        everything.ShouldNotBeEmpty();
        everything.ShouldNotContain("Environment_UpdateEnvironmentProtection", "human-only");
        everything.Select(id => catalog[id].Operation.Agent).ShouldAllBe(a => !a.HumanOnly && a.PlanRequired != AgentOperationFacts.PlanNotAvailable);
    }

    [Fact]
    public async Task TheSearch_HidesWhatTheCallersRoleCannotDo_AndAnAdministratorSeesIt()
    {
        var deployers = await AllHitsAsync(_deployersAgentKey, "any");
        var owners = await AllHitsAsync(_ownersAgentKey, "any");
        var administrators = await AllHitsAsync(await CreateAgentKeyAsync(_administrator.Jwt), "any");
        var held = BuiltInRoles.ProjectDeployer.Permissions.Select(p => p.ToString()).ToHashSet();
        var catalog = Catalog().Operations.ToDictionary(o => o.Operation.OperationId);

        deployers.ShouldContain("Environment_GetEnvironment");
        deployers.ShouldNotContain("Environment_UpdateEnvironment", "a Project Deployer holds no EnvironmentEdit anywhere");
        deployers.SelectMany(id => catalog[id].Permissions).ShouldAllBe(p => p.UnlessSelf || held.Contains(p.Name));
        owners.ShouldContain("Environment_UpdateEnvironment");
        administrators.Count.ShouldBeGreaterThan(owners.Count, "system-level operations (spaces, users, roles) are an administrator's only");
    }

    [Theory]
    [InlineData("read")]
    [InlineData("change")]
    public async Task TheKind_NarrowsTheSearch(string kind)
    {
        var page = await SendAsync(null, _ownersAgentKey, $"{Operations}?kind={kind}&take=500");

        page.Status.ShouldBe(HttpStatusCode.OK, page.Raw);
        page.Data!["items"]!.AsArray().ShouldAllBe(o => o!["kind"]!.GetValue<string>() == kind);
    }

    [Fact]
    public async Task AnUnknownKind_Is400()
    {
        var refused = await SendAsync(null, _ownersAgentKey, $"{Operations}?kind=write");

        refused.Status.ShouldBe(HttpStatusCode.BadRequest, refused.Raw);
    }

    // ── Describe ────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheDescription_SplitsRouteFromBody_AndCarriesTheDataSchemaPermissionsSpaceAndAnExample()
    {
        var described = await SendAsync(null, _ownersAgentKey, $"{Operations}/Environment_UpdateEnvironment");
        var data = described.Data!;

        described.Status.ShouldBe(HttpStatusCode.OK, described.Raw);
        data["operation"]!["operationId"]!.GetValue<string>().ShouldBe("Environment_UpdateEnvironment");
        data["routeParameters"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()).ShouldBe(["id"]);
        data["routeParameters"]![0]!["schema"]!["type"]!.GetValue<string>().ShouldBe("integer");
        data["inputSchema"]!["properties"]!["name"]!["type"]!.GetValue<string>().ShouldBe("string");
        data["inputSchema"]!["properties"]!["id"].ShouldBeNull();
        data["dataSchema"]!["properties"]!["environment"].ShouldNotBeNull();
        data["permissions"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()).ShouldBe(["EnvironmentEdit"]);
        data["space"]!["scoped"]!.GetValue<bool>().ShouldBeTrue();
        data["example"]!["routeValues"]!["id"]!.GetValue<int>().ShouldBe(0);
        data["example"]!["input"]!["name"]!.GetValue<string>().ShouldBe(string.Empty);
        described.Raw.ShouldNotContain("$ref");
    }

    // A REST caller sends a GET's input in the query string (the route ignores a body) and a POST's as a JSON body.
    [Theory]
    [InlineData("Environment_ListEnvironments", "query", "take")]
    [InlineData("Environment_CreateEnvironment", "body", "name")]
    public async Task TheDescription_SaysWhereTheInputGoes(string operationId, string location, string property)
    {
        var described = await SendAsync(null, _ownersAgentKey, $"{Operations}/{operationId}");

        described.Status.ShouldBe(HttpStatusCode.OK, described.Raw);
        described.Data!["inputLocation"]!.GetValue<string>().ShouldBe(location);
        described.Data["example"]!["inputLocation"]!.GetValue<string>().ShouldBe(location);
        described.Data["inputSchema"]!["properties"]![property].ShouldNotBeNull();
    }

    [Fact]
    public async Task AListsQueryInput_IsWhatTheRouteBinds()
    {
        var list = await SendAsync(null, _ownersAgentKey, $"{Operations}/Environment_ListEnvironments");
        var take = list.Data!["inputSchema"]!["properties"]!["take"]!;

        (await SendAsync(null, _ownersAgentKey, "/api/v2/environments?take=1")).Data!["items"]!.AsArray().Count.ShouldBeLessThanOrEqualTo(1);
        take["type"]!.GetValue<string>().ShouldBe("integer");
    }

    [Fact]
    public async Task ASecretInABody_IsMarked()
    {
        var described = await SendAsync(null, _ownersAgentKey, $"{Operations}/VariableSet_UpdateVariableSet");

        described.Status.ShouldBe(HttpStatusCode.OK, described.Raw);
        described.Data!["inputSchema"]!["properties"]!["variables"]!["items"]!["properties"]!["value"]![SecretFieldSchemaFilter.WhenExtension]!.GetValue<string>().ShouldBe("isSensitive");
    }

    [Theory]
    [InlineData("Nope_Nothing")]
    [InlineData("Environment_UpdateEnvironment_Legacy")]
    public async Task AnOperationNoAgentCanName_Is404(string operationId)
    {
        (await SendAsync(null, _ownersAgentKey, $"{Operations}/{operationId}")).Status.ShouldBe(HttpStatusCode.NotFound);
    }

    // ── The gate ────────────────────────────────────────────────────────────

    // The contract is server-level: an agent reads it whatever the policy of the space it names, so it can learn where it may work.
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task AnAgent_ReadsTheContract_InAReadOnlyOrDisabledSpace(int access)
    {
        await SetPolicyAsync(access, 1);

        var context = await SendAsync(null, _ownersAgentKey, Context);
        var search = await SendAsync(null, _ownersAgentKey, Operations);
        var describe = await SendAsync(null, _ownersAgentKey, $"{Operations}/Environment_UpdateEnvironment");
        var environments = await SendAsync(null, _ownersAgentKey, "/api/v2/environments");

        context.Status.ShouldBe(HttpStatusCode.OK, context.Raw);
        search.Status.ShouldBe(HttpStatusCode.OK, search.Raw);
        describe.Status.ShouldBe(HttpStatusCode.OK, describe.Raw);
        environments.Status.ShouldBe(access == 3 ? HttpStatusCode.Forbidden : HttpStatusCode.OK, "the gate still decides the space's own operations");
    }

    // ── OpenAPI ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("/api/v2/agents/context", typeof(GetAgentContextRequest))]
    [InlineData("/api/v2/agents/operations", typeof(SearchOperationsRequest))]
    [InlineData("/api/v2/agents/operations/{operationId}", typeof(DescribeOperationRequest))]
    public async Task TheCanonicalDocument_ShowsTheContractRoutes_WithTheirSummaries(string path, Type message)
    {
        var operation = (await CanonicalDocumentAsync()).Paths[path].Operations[OperationType.Get];

        operation.Summary.ShouldBe(MessageMetadata.SummaryOf(message));
        ((OpenApiBoolean)((OpenApiObject)operation.Extensions[AiAgentFilter.Extension])["allowedWhenReadOnly"]).Value.ShouldBeTrue();
    }

    // The catalog and the document are read from the same sources; this proves it for every operation an agent can name, field by field.
    [Fact]
    public async Task EveryCatalogedOperation_IsExactlyWhatTheCanonicalDocumentPublishes()
    {
        var document = await CanonicalDocumentAsync();
        var drift = new List<string>();

        foreach (var cataloged in Catalog().Operations) drift.AddRange(DriftOf(document, cataloged, Catalog().Describe(cataloged.Operation.OperationId)));

        Catalog().Operations.Count.ShouldBeGreaterThan(100, "the catalog must see the canonical route table");
        drift.ShouldBeEmpty();
    }

    [Fact]
    public async Task EveryDescribedBody_IsTheDocumentsRequestBody_Flattened()
    {
        var document = await CanonicalDocumentAsync();
        var drift = new List<string>();
        var compared = 0;

        foreach (var cataloged in Catalog().Operations)
        {
            var operation = OperationOf(document, cataloged.Operation);

            if (operation.RequestBody?.Content.TryGetValue("application/json", out var json) != true) continue;

            var description = Catalog().Describe(cataloged.Operation.OperationId);
            var published = WithoutProperties(OpenApiSchemaFlattener.Flatten(json.Schema, document.Components.Schemas), RouteBoundProperties(cataloged.Operation.OperationId));
            var described = JsonNode.Parse(description.InputSchema!.Value.GetRawText());

            compared++;

            if (!JsonNode.DeepEquals(published, described)) drift.Add($"{cataloged.Operation.OperationId}:\n  document {published.ToJsonString()}\n  catalog  {described!.ToJsonString()}");
        }

        compared.ShouldBeGreaterThan(50);
        drift.ShouldBeEmpty();
    }

    [Fact]
    public async Task EveryDescribedReadsQueryParameters_AreInItsBodyOrRoute()
    {
        var document = await CanonicalDocumentAsync();
        var missing = new List<string>();

        foreach (var cataloged in Catalog().Operations.Where(o => o.Operation.HttpMethod is "GET" or "DELETE"))
        {
            var description = Catalog().Describe(cataloged.Operation.OperationId);
            var body = JsonNode.Parse(description.InputSchema!.Value.GetRawText())!["properties"]?.AsObject().Select(p => p.Key) ?? [];
            var known = body.Concat(description.RouteParameters.Select(p => p.Name)).Concat(RouteBoundProperties(cataloged.Operation.OperationId)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var parameters = OperationOf(document, cataloged.Operation).Parameters.Where(p => p.In is ParameterLocation.Query or ParameterLocation.Path).Select(p => p.Name.Split('.', '[')[0]);

            var unbindable = ReadOnlyProperties(cataloged.Operation.OperationId);

            missing.AddRange(parameters.Where(p => !known.Contains(p) && !unbindable.Contains(p)).Select(p => $"{cataloged.Operation.OperationId}: {p}"));
        }

        missing.ShouldBeEmpty();
    }

    // ── Drift ───────────────────────────────────────────────────────────────

    private static IEnumerable<string> DriftOf(OpenApiDocument document, CatalogedOperation cataloged, AgentOperationDescriptionDto description)
    {
        var hit = cataloged.Operation;
        var operation = OperationOf(document, hit);

        if (operation == null)
        {
            yield return $"{hit.OperationId}: {hit.HttpMethod} {hit.Path} is not in the document";
            yield break;
        }

        var agent = (OpenApiObject)operation.Extensions[AiAgentFilter.Extension];
        var permissions = ((OpenApiArray)operation.Extensions[PermissionsFilter.Extension]).Cast<OpenApiObject>().Select(p => $"{((OpenApiString)p["name"]).Value}:{((OpenApiString)p["scope"]).Value}:{p.ContainsKey("unlessSelf")}:{Text(p.TryGetValue("unlessNamed", out var named) ? named : null)}");
        var space = (OpenApiObject)operation.Extensions[SpaceScopeFilter.Extension];

        if (operation.OperationId != hit.OperationId) yield return $"{hit.OperationId}: document id {operation.OperationId}";
        if (operation.Summary != hit.Summary) yield return $"{hit.OperationId}: summary '{operation.Summary}' vs '{hit.Summary}'";
        if (Text(operation.Extensions.TryGetValue(MessageFilter.RiskExtension, out var risk) ? (IOpenApiAny)risk : null) != hit.Risk?.ToString()) yield return $"{hit.OperationId}: risk";
        if (Flag(agent, "humanOnly") != hit.Agent.HumanOnly || Flag(agent, "plannable") != hit.Agent.Plannable || Flag(agent, "idempotencyKeyRequired") != hit.Agent.IdempotencyKeyRequired || Flag(agent, "allowedWhenReadOnly") != hit.Agent.AllowedWhenReadOnly || Text(agent["planRequired"]) != hit.Agent.PlanRequired) yield return $"{hit.OperationId}: x-squid-agent";
        if (!permissions.SequenceEqual(cataloged.Permissions.Select(p => $"{p.Name}:{p.Scope}:{p.UnlessSelf}:{p.UnlessNamed}"))) yield return $"{hit.OperationId}: x-squid-permissions";
        if (Flag(space, "scoped") != description.Space.Scoped || Flag(space, "required") != description.Space.Required || Text(space.TryGetValue("header", out var header) ? header : null) != description.Space.Header) yield return $"{hit.OperationId}: x-squid-space";
        if (!description.Permissions.Select(p => p.Name).SequenceEqual(cataloged.Permissions.Select(p => p.Name)) || JsonSerializer.Serialize(description.Operation) != JsonSerializer.Serialize(hit)) yield return $"{hit.OperationId}: the description's operation is not the search hit";
    }

    private static OpenApiOperation OperationOf(OpenApiDocument document, AgentOperationDto operation) => document.Paths.TryGetValue(operation.Path, out var item) && item.Operations.TryGetValue(Enum.Parse<OperationType>(operation.HttpMethod, ignoreCase: true), out var found) ? found : null;

    private static bool Flag(OpenApiObject value, string name) => value.TryGetValue(name, out var flag) && ((OpenApiBoolean)flag).Value;

    private static string Text(IOpenApiAny value) => (value as OpenApiString)?.Value;

    private static JsonNode WithoutProperties(JsonObject schema, IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            if (schema["properties"] is JsonObject properties && properties.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Key is { } key) properties.Remove(key);

            if (schema["required"] is JsonArray required && required.FirstOrDefault(r => string.Equals(r?.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase)) is { } listed) required.Remove(listed);
        }

        return schema;
    }

    // The message properties the route values fill (a route value may name a property of another name, [FromRouteValue]).
    private IEnumerable<string> RouteBoundProperties(string operationId)
    {
        var operation = _fixture.Services.GetRequiredService<CanonicalOperations>().Find(operationId);

        return operation.RouteParameters.Select(p => RouteValueBinder.FindProperty(operation.MessageType, p)?.Name).Where(n => n != null).ToList();
    }

    // A computed property (no setter) can never be bound, though the API explorer lists it as a query parameter; the body rightly leaves it out.
    private HashSet<string> ReadOnlyProperties(string operationId) => _fixture.Services.GetRequiredService<CanonicalOperations>().Find(operationId).MessageType.GetProperties().Where(p => !p.CanWrite).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    // ── Calls ───────────────────────────────────────────────────────────────

    private IOperationCatalog Catalog() => _fixture.Services.GetRequiredService<IOperationCatalog>();

    private async Task<OpenApiDocument> CanonicalDocumentAsync() => OpenApiHttp.Parse(await OpenApiHttp.ReadDocumentJsonAsync(_fixture, OpenApiDocuments.Canonical)).Document;

    private async Task<List<string>> AllHitsAsync(string apiKey, string kind)
    {
        var page = await SendAsync(null, apiKey, $"{Operations}?kind={kind}&take=500");

        page.Status.ShouldBe(HttpStatusCode.OK, page.Raw);
        page.Data!["totalCount"]!.GetValue<int>().ShouldBe(page.Data["items"]!.AsArray().Count, "one page holds them all");

        return page.Data["items"]!.AsArray().Select(o => o!["operationId"]!.GetValue<string>()).ToList();
    }

    private async Task SetPolicyAsync(int access, int mediumMode)
    {
        // A system administrator is no member of the space, so it names the space in the body instead of X-Space-Id.
        var set = await Send(_administrator.Jwt, null, HttpMethod.Put, Policy, new { spaceId = 1, agentAccess = access, mediumRiskMode = mediumMode }, spaceHeader: false);

        set.Status.ShouldBe(HttpStatusCode.OK, set.Raw);
    }

    private async Task<string> CreateAgentKeyAsync(string jwt)
    {
        var created = await Send(jwt, null, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose = $"agent contract e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent }, spaceHeader: false);

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        return created.Data!["apiKey"]!.GetValue<string>();
    }

    private Task<RoutingAnswer> SendAsync(string jwt, string apiKey, string path) => Send(jwt, apiKey, HttpMethod.Get, path, null);

    private async Task<RoutingAnswer> Send(string jwt, string apiKey, HttpMethod method, string path, object body, bool spaceHeader = true)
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
