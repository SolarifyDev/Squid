using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Api.Routing;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.E2ETests.Infrastructure;
using Xunit;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: MachineController's legacy and canonical routes over HTTP through the real API host (Program host builder + Startup:
/// authentication by JWT and by API key, MVC conventions and filters, the Mediator pipeline with space membership, authorization, role scope
/// and validation) on a TestServer over a real, isolated Postgres database and Redis, with users holding real built-in roles through teams.
/// Covers same bodies on corresponding routes, the real statuses canonical routes answer (200/400/403/404) against legacy HTTP 200, route
/// ids that a body or query cannot redirect, two-space list isolation, a role scoped to one environment, the deprecation headers of legacy
/// routes with a successor — and that the routes field agents and install scripts call stay legacy-only and never advertise deprecation.
/// </summary>
[Trait("Category", "E2E")]
public class MachineCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<MachineCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const int SpaceId = 1;
    private const int Missing = 987654;
    private const string DeprecationSince20261201 = "@1796083200";

    // Agents in the field and install scripts call these; they keep their legacy route forever, with no successor and no deprecation signal.
    private static readonly string[] FieldAgentRoutes =
    [
        "POST api/machines/register/kubernetes-agent",
        "POST api/machines/register/kubernetes-api",
        "POST api/machines/register/openclaw",
        "POST api/machines/register/ssh",
        "POST api/machines/register/tentacle-polling",
        "POST api/machines/register/tentacle-listening",
        "POST api/machines/generate-tentacle-install-script",
        "POST api/machines/generate-kubernetes-agent-install-script",
        "POST api/machines/generate-kubernetes-agent-upgrade-script",
        "GET api/machines/latest-agent-version",
        "GET api/machines/tentacle-downloads",
        "GET api/machines/connection-status",
    ];

    private readonly ApiHostE2EFixture<MachineCanonicalRoutesE2ETests> _fixture;

    private InfrastructureApi _owner;
    private InfrastructureApi _viewer;

    public MachineCanonicalRoutesE2ETests(ApiHostE2EFixture<MachineCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _owner = new InfrastructureApi(_fixture.Client, await InfrastructureTestUsers.CreateAsync(_fixture, BuiltInRoles.SpaceOwner, SpaceId));
        _viewer = new InfrastructureApi(_fixture.Client, await InfrastructureTestUsers.CreateAsync(_fixture, BuiltInRoles.ProjectViewer, SpaceId));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task List_CanonicalPagesTheSameMachinesTheLegacyListShows_WithJwtOrApiKey(bool useApiKey)
    {
        await SeedMachineAsync(SpaceId);
        await SeedMachineAsync(SpaceId);

        var api = useApiKey ? _owner.WithApiKey() : _owner;
        var legacy = await api.SendAsync("GET", "/api/machines/list?pageIndex=1&pageSize=500");
        var canonical = await api.SendAsync("GET", "/api/v2/machines?take=500");

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Data["items"]!.ToJsonString().ShouldBe(InNameOrder(legacy.Data["machines"]!).ToJsonString());
        canonical.Data["totalCount"]!.GetValue<int>().ShouldBe(legacy.Data["count"]!.GetValue<int>());
    }

    [Fact]
    public async Task Get_AnswersTheMachineAsListed_AndNotFoundForAMissingOrForeignMachine()
    {
        var own = await SeedMachineAsync(SpaceId);
        var foreign = await SeedMachineAsync(await SpaceIsolation.CreateSpaceAsync(_fixture));

        var list = await _owner.SendAsync("GET", "/api/v2/machines?take=500");
        var found = await _owner.SendAsync("GET", $"/api/v2/machines/{own}");

        found.Status.ShouldBe(HttpStatusCode.OK);
        found.Data!.ToJsonString().ShouldBe(list.Data["items"]!.AsArray().Single(m => m!["id"]!.GetValue<int>() == own)!.ToJsonString());
        (await _owner.SendAsync("GET", $"/api/v2/machines/{Missing}")).Status.ShouldBe(HttpStatusCode.NotFound);
        (await _owner.SendAsync("GET", $"/api/v2/machines/{foreign}")).Status.ShouldBe(HttpStatusCode.NotFound, "a machine of another space is not found in this one");
    }

    [Theory]
    [InlineData("PUT", "/api/v2/machines/{0}", "{\"name\":\"missing\"}")]
    [InlineData("DELETE", "/api/v2/machines/{0}", null)]
    [InlineData("POST", "/api/v2/machines/{0}/connection-tests", null)]
    [InlineData("POST", "/api/v2/machines/{0}/connection-tests/draft", "{\"clusterUrl\":\"https://127.0.0.1:1\"}")]
    [InlineData("POST", "/api/v2/machines/{0}/upgrades", "{}")]
    [InlineData("GET", "/api/v2/machines/{0}/upgrade-info", null)]
    public async Task MissingMachine_CanonicalAnswersHttp404(string method, string template, string body)
    {
        var response = await _owner.SendAsync(method, string.Format(template, Missing), body);

        response.Status.ShouldBe(HttpStatusCode.NotFound);
        response.Code.ShouldBe(404);
    }

    [Theory]
    [InlineData("POST", "/api/machines/update", "{\"machineId\":987654,\"name\":\"missing\"}", "PUT", "/api/v2/machines/987654", "{\"name\":\"missing\"}")]
    [InlineData("POST", "/api/machines/987654/test-connection", null, "POST", "/api/v2/machines/987654/connection-tests", null)]
    [InlineData("POST", "/api/machines/987654/upgrade", "{}", "POST", "/api/v2/machines/987654/upgrades", "{}")]
    public async Task MissingMachine_LegacyAnswersHttp200_WithTheSameEnvelope(string legacyMethod, string legacyPath, string legacyBody, string canonicalMethod, string canonicalPath, string canonicalBody)
    {
        var legacy = await _owner.SendAsync(legacyMethod, legacyPath, legacyBody);
        var canonical = await _owner.SendAsync(canonicalMethod, canonicalPath, canonicalBody);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData("POST", "/api/machines/{0}/health-check", "/api/v2/machines/{0}/health-checks", null, HttpStatusCode.OK)]
    [InlineData("GET", "/api/machines/{0}/upgrade-events", "/api/v2/machines/{0}/upgrade-events", null, HttpStatusCode.OK)]
    [InlineData("GET", "/api/machines/{0}/upgrade-log", "/api/v2/machines/{0}/upgrade-log", null, HttpStatusCode.OK)]
    [InlineData("GET", "/api/machines/{0}/upgrade-status", "/api/v2/machines/{0}/upgrade-status", null, HttpStatusCode.OK)]
    [InlineData("GET", "/api/machines/{0}/connection-log?maxEntries=5", "/api/v2/machines/{0}/connection-log?maxEntries=5", null, HttpStatusCode.OK)]
    [InlineData("POST", "/api/machines/test-connection/kubernetes-api", "/api/v2/machines/connection-tests/kubernetes-api", "{\"spaceId\":1,\"clusterUrl\":\"\"}", HttpStatusCode.BadRequest)]
    public async Task Operations_CanonicalAnswersWhatTheLegacyRouteAnswers_WithTheRealStatus(string method, string legacyTemplate, string canonicalTemplate, string body, HttpStatusCode expectedStatus)
    {
        var machineId = await SeedMachineAsync(SpaceId, isDisabled: true);

        var legacy = await _owner.SendAsync(method, string.Format(legacyTemplate, machineId), body);
        var canonical = await _owner.SendAsync(method, string.Format(canonicalTemplate, machineId), body);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(expectedStatus);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Fact]
    public async Task Update_TheRouteIdWins_OverTheMachineIdInTheBody()
    {
        var target = await SeedMachineAsync(SpaceId);
        var bystander = await SeedMachineAsync(SpaceId);
        var name = $"renamed-{Guid.NewGuid():N}";

        var response = await _owner.SendAsync("PUT", $"/api/v2/machines/{target}", new { machineId = bystander, name });

        response.Status.ShouldBe(HttpStatusCode.OK);
        (await NameOfAsync(target)).ShouldBe(name);
        (await NameOfAsync(bystander)).ShouldNotBe(name, "a machine id in the body must never redirect a canonical update");
    }

    [Fact]
    public async Task Delete_TheRouteIdWins_OverConflictingQueryAndBodyIds()
    {
        var target = await SeedMachineAsync(SpaceId);
        var bystander = await SeedMachineAsync(SpaceId);

        var response = await _owner.SendAsync("DELETE", $"/api/v2/machines/{target}?ids={bystander}", new { ids = new[] { bystander } });

        response.Status.ShouldBe(HttpStatusCode.OK);
        (await NameOfAsync(target)).ShouldBeNull("the machine named by the URL must be deleted");
        (await NameOfAsync(bystander)).ShouldNotBeNull("an id in the query string or body must never redirect a canonical delete");
    }

    [Theory]
    [InlineData("POST", "/api/machines/update", "{\"machineId\":{0},\"name\":\"denied\"}", "PUT", "/api/v2/machines/{0}", "{\"name\":\"denied\"}")]
    [InlineData("POST", "/api/machines/delete", "{\"ids\":[{0}]}", "DELETE", "/api/v2/machines/{0}", null)]
    [InlineData("POST", "/api/machines/{0}/health-check", null, "POST", "/api/v2/machines/{0}/health-checks", null)]
    public async Task PermissionDenied_LegacyAnswersHttp200_CanonicalAnswersHttp403_WithTheSameEnvelope(string legacyMethod, string legacyPath, string legacyBody, string canonicalMethod, string canonicalPath, string canonicalBody)
    {
        var machineId = (await SeedMachineAsync(SpaceId)).ToString();

        var legacy = await _viewer.SendAsync(legacyMethod, legacyPath.Replace("{0}", machineId), legacyBody?.Replace("{0}", machineId));
        var canonical = await _viewer.SendAsync(canonicalMethod, canonicalPath.Replace("{0}", machineId), canonicalBody);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Code.ShouldBe(403);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData("GET", "/api/machines/list", "/api/v2/machines")]
    [InlineData("POST", "/api/machines/{0}/health-check", "/api/v2/machines/{0}/health-checks")]
    [InlineData("GET", "/api/machines/{0}/upgrade-log", "/api/v2/machines/{0}/upgrade-log")]
    [InlineData("POST", "/api/machines/delete", "/api/v2/machines")]
    public async Task LegacyRoutesWithASuccessor_AdvertiseDeprecationAndTheSuccessor_CanonicalRoutesDoNot(string method, string legacyTemplate, string successorTemplate)
    {
        var machineId = await SeedMachineAsync(SpaceId, isDisabled: true);
        var body = method == "POST" && legacyTemplate.EndsWith("delete") ? new { ids = new[] { Missing } } : null;

        var legacy = await _owner.SendAsync(method, string.Format(legacyTemplate, machineId), body);
        var canonical = await _owner.SendAsync(method == "POST" && body != null ? "GET" : method, string.Format(successorTemplate, machineId));

        legacy.Header("Deprecation").ShouldBe(DeprecationSince20261201);
        legacy.Header("Link").ShouldBe($"<{string.Format(successorTemplate, machineId)}>; rel=\"successor-version\"");
        canonical.Header("Deprecation").ShouldBeNull();
        canonical.Header("Link").ShouldBeNull();
    }

    [Fact]
    public void RoutesFieldAgentsCall_StayLegacyOnly_WithoutASuccessorOrADeprecationSignal()
    {
        var endpoints = _fixture.ControllerEndpoints().ToDictionary(e => $"{e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Single()} {e.RoutePattern.RawText}");

        foreach (var route in FieldAgentRoutes)
        {
            endpoints.ShouldContainKey(route);
            endpoints[route].Metadata.GetMetadata<LegacyRouteMetadata>().ShouldBeNull($"{route} is called by agents in the field and must never answer with deprecation headers");
        }
    }

    [Fact]
    public async Task RouteFieldAgentsCall_AnswersWithoutDeprecationHeaders()
    {
        var response = await _owner.SendAsync("GET", "/api/machines/connection-status?subscriptionId=none");

        response.Status.ShouldBe(HttpStatusCode.OK);
        response.Header("Deprecation").ShouldBeNull();
        response.Header("Link").ShouldBeNull();
    }

    [Fact]
    public async Task CanonicalList_ShowsOnlyTheRequestSpace()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var jwt = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, SpaceId, spaceB);

        var violations = await SpaceIsolation.ViolationsAsync(_fixture.Client, jwt, new SpaceScopedList("/api/v2/machines", spaceId => SeedMachineAsync(spaceId)), (SpaceId, spaceB));

        violations.ShouldBeEmpty();
    }

    [Fact]
    public async Task ScopedCaller_SeesOnlyTheMachinesOfItsEnvironments_OnTheCanonicalListAsOnTheLegacyList()
    {
        var inScope = await SeedEnvironmentAsync();
        var outOfScope = await SeedEnvironmentAsync();
        var visible = await SeedMachineAsync(SpaceId, environmentId: inScope);
        var hidden = await SeedMachineAsync(SpaceId, environmentId: outOfScope);
        var scoped = new InfrastructureApi(_fixture.Client, await InfrastructureTestUsers.CreateAsync(_fixture, BuiltInRoles.SpaceOwner, SpaceId, inScope));

        var canonical = await scoped.SendAsync("GET", "/api/v2/machines?take=500");
        var legacy = await scoped.SendAsync("GET", "/api/machines/list?pageIndex=1&pageSize=500");
        var ids = canonical.Data["items"]!.AsArray().Select(m => m!["id"]!.GetValue<int>()).ToList();

        ids.ShouldContain(visible);
        ids.ShouldNotContain(hidden, "a role scoped to one environment must not list a machine of another");
        ids.ShouldBe(legacy.Data["machines"]!.AsArray().Select(m => m!["id"]!.GetValue<int>()), ignoreOrder: true);
        canonical.Data["totalCount"]!.GetValue<int>().ShouldBe(ids.Count);
        (await scoped.SendAsync("GET", $"/api/v2/machines/{hidden}")).Status.ShouldBe(HttpStatusCode.Forbidden, "a machine outside the role's scope is refused by the scope check");
    }

    // A stored endpoint secret only ever goes to the address it was entered for: an edit or a draft connection test that moves the address while
    // keeping the secret (masked, or left out) answers 400 naming the field, and the stored target is unchanged.
    [Fact]
    public async Task Update_MovingAnOpenClawGatewayWhileKeepingItsToken_Is400_AndTheTargetIsUnchanged()
    {
        var id = await SeedEndpointAsync("""{"CommunicationStyle":"OpenClaw","BaseUrl":"https://oc.internal","InlineGatewayToken":"gw-secret"}""");

        var response = await _owner.SendAsync("PUT", $"/api/v2/machines/{id}", new { baseUrl = "https://attacker.example", inlineGatewayToken = "********" });

        response.Status.ShouldBe(HttpStatusCode.BadRequest, response.Raw);
        response.Raw.ShouldContain("BaseUrl");
        response.Raw.ShouldContain("InlineGatewayToken");
        (await EndpointOfAsync(id)).ShouldContain("https://oc.internal");
    }

    [Fact]
    public async Task DraftConnectionTest_MovingTheProxyWhileKeepingItsPassword_Is400_BeforeAnythingIsProbed()
    {
        var id = await SeedEndpointAsync("""{"CommunicationStyle":"KubernetesApi","ClusterUrl":"https://127.0.0.1:1","UsePodServiceAccount":true,"Proxy":{"Host":"proxy.internal","Port":"3128","Username":"u","Password":"proxy-secret"}}""");

        var response = await _owner.SendAsync("POST", $"/api/v2/machines/{id}/connection-tests/draft", new { proxy = new { host = "attacker.example", password = "********" } });

        response.Status.ShouldBe(HttpStatusCode.BadRequest, response.Raw);
        response.Raw.ShouldContain("Host");
        response.Raw.ShouldContain("Password");
    }

    private async Task<int> SeedEndpointAsync(string endpoint)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var machine = new Machine { Name = $"machine-{suffix}", Slug = $"machine-{suffix}", Roles = "[\"web\"]", EnvironmentIds = "[]", SpaceId = SpaceId, Endpoint = endpoint };

        await InsertAsync(machine);

        return machine.Id;
    }

    private Task<string> EndpointOfAsync(int id) => _fixture.Run<IRepository, string>(r => r.QueryNoTracking<Machine>(m => m.Id == id).Select(m => m.Endpoint).SingleAsync());

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static JsonArray InNameOrder(JsonNode machines) => new(machines.AsArray().OrderBy(m => m!["name"]!.GetValue<string>(), StringComparer.Ordinal).ThenBy(m => m!["id"]!.GetValue<int>()).Select(m => m!.DeepClone()).ToArray());

    private async Task<int> SeedMachineAsync(int spaceId, bool isDisabled = false, int environmentId = 0)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var machine = new Machine { Name = $"machine-{suffix}", Slug = $"machine-{suffix}", IsDisabled = isDisabled, Roles = "[\"web\"]", EnvironmentIds = DeploymentTargetFinder.SerializeIds(environmentId == 0 ? [] : [environmentId]), SpaceId = spaceId, Endpoint = $$"""{"CommunicationStyle":"TentaclePolling","SubscriptionId":"sub-{{suffix}}","Thumbprint":"THUMB-{{suffix}}"}""" };

        await InsertAsync(machine);

        return machine.Id;
    }

    private async Task<int> SeedEnvironmentAsync()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var environment = new DeploymentEnvironment { Name = $"env-{suffix}", Slug = $"env-{suffix}", SpaceId = SpaceId };

        await InsertAsync(environment);

        return environment.Id;
    }

    private Task InsertAsync<T>(T entity) where T : class, IEntity => _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        await repository.InsertAsync(entity).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
    });

    private Task<string> NameOfAsync(int machineId) => _fixture.Run<IRepository, string>(async repository => (await repository.QueryNoTracking<Machine>(m => m.Id == machineId).FirstOrDefaultAsync().ConfigureAwait(false))?.Name);
}
