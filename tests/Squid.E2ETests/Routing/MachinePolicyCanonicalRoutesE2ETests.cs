using System.Net;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: MachinePolicyController's legacy and canonical routes over HTTP through the real API host (authentication by JWT and by
/// API key, MVC conventions and filters, the Mediator pipeline with authorization and validation) on a TestServer over a real, isolated
/// Postgres database. Covers create with 201 and a resolving Location, same bodies on corresponding routes, real statuses (201/403/404)
/// against legacy HTTP 200, route ids a body cannot redirect, and the deprecation headers of legacy routes with a successor. Machine
/// policies stay listed to and assignable from every space (an owner decision), so the two-space isolation check deliberately does not
/// apply: the canonical list is pinned to list exactly what the legacy list lists, every space's policies, from any space.
/// </summary>
[Trait("Category", "E2E")]
public class MachinePolicyCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<MachinePolicyCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const int SpaceId = 1;
    private const int Missing = 987654;
    private const string DeprecationSince20261201 = "@1796083200";

    private readonly ApiHostE2EFixture<MachinePolicyCanonicalRoutesE2ETests> _fixture;

    private InfrastructureApi _owner;
    private InfrastructureApi _viewer;

    public MachinePolicyCanonicalRoutesE2ETests(ApiHostE2EFixture<MachinePolicyCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _owner = new InfrastructureApi(_fixture.Client, await InfrastructureTestUsers.CreateAsync(_fixture, BuiltInRoles.SpaceOwner, SpaceId));
        _viewer = new InfrastructureApi(_fixture.Client, await InfrastructureTestUsers.CreateAsync(_fixture, BuiltInRoles.ProjectViewer, SpaceId));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task MachinePolicies_StayListedToAndAssignableFromEverySpace()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var ownerInB = new InfrastructureApi(_fixture.Client, await InfrastructureTestUsers.CreateAsync(_fixture, BuiltInRoles.SpaceOwner, spaceB));
        var policyOfA = await CreateAsync(SpaceId);
        var machineInB = await SeedMachineAsync(spaceB);

        var canonical = await ownerInB.SendAsync("GET", "/api/v2/machine-policies?take=500", spaceId: spaceB);
        var legacy = await ownerInB.SendAsync("GET", "/api/machine-policies/list", spaceId: spaceB);
        var assigned = await ownerInB.SendAsync("PUT", $"/api/v2/machines/{machineInB}", new { machinePolicyId = policyOfA }, spaceId: spaceB);

        canonical.Data["items"]!.AsArray().Select(p => p!["id"]!.GetValue<int>()).ShouldContain(policyOfA, "a policy of space A is listed in space B");
        canonical.Data["items"]!.AsArray().Select(p => p!["id"]!.GetValue<int>()).ShouldBe(legacy.Data["machinePolicies"]!.AsArray().Select(p => p!["id"]!.GetValue<int>()), ignoreOrder: true);
        canonical.Data["totalCount"]!.GetValue<int>().ShouldBe(legacy.Data["machinePolicies"]!.AsArray().Count);
        assigned.Status.ShouldBe(HttpStatusCode.OK);
        assigned.Data["machinePolicyId"]!.GetValue<int>().ShouldBe(policyOfA, "a policy of space A is assignable to a machine of space B");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task List_CanonicalPagesExactlyTheLegacyListsPolicies_WithJwtOrApiKey(bool useApiKey)
    {
        await CreateAsync(SpaceId);

        var api = useApiKey ? _owner.WithApiKey() : _owner;
        var legacy = await api.SendAsync("GET", "/api/machine-policies/list");
        var canonical = await api.SendAsync("GET", "/api/v2/machine-policies?take=500");

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Data["items"]!.AsArray().Select(p => p!.ToJsonString()).ShouldBe(legacy.Data["machinePolicies"]!.AsArray().Select(p => p!.ToJsonString()), ignoreOrder: true);
    }

    [Fact]
    public async Task Create_Answers201_WithALocationThatReadsThePolicy_AndIgnoresAnIdInTheBody()
    {
        var existing = await CreateAsync(SpaceId);

        var created = await _owner.SendAsync("POST", "/api/v2/machine-policies", new { machinePolicy = new { id = existing, name = "created", spaceId = SpaceId } });
        var read = await _owner.SendAsync("GET", created.Headers.Location!.ToString());

        created.Status.ShouldBe(HttpStatusCode.Created);
        created.Data["id"]!.GetValue<int>().ShouldNotBe(existing, "a canonical create never edits an existing policy");
        created.Headers.Location!.ToString().ShouldBe($"/api/v2/machine-policies/{created.Data["id"]}");
        read.Status.ShouldBe(HttpStatusCode.OK);
        read.Data!.ToJsonString().ShouldBe(created.Data!.ToJsonString());
    }

    [Fact]
    public async Task Create_LegacySaveAndCanonicalCreate_AnswerTheSameEnvelope_ApartFromTheIdAndTheStatus()
    {
        var body = new { machinePolicy = new { name = "same-shape", description = "d", spaceId = SpaceId } };

        var legacy = await _owner.SendAsync("POST", "/api/machine-policies/save", body);
        var canonical = await _owner.SendAsync("POST", "/api/v2/machine-policies", body);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.Created);
        WithoutId(canonical).ShouldBe(WithoutId(legacy).Replace("\"code\":200", "\"code\":201"));
    }

    [Fact]
    public async Task Update_TheRouteIdWins_OverTheIdInTheBody()
    {
        var target = await CreateAsync(SpaceId);
        var bystander = await CreateAsync(SpaceId);

        var response = await _owner.SendAsync("PUT", $"/api/v2/machine-policies/{target}", new { id = bystander, machinePolicy = new { id = bystander, name = "renamed", spaceId = SpaceId } });

        response.Status.ShouldBe(HttpStatusCode.OK);
        response.Data["id"]!.GetValue<int>().ShouldBe(target);
        (await _owner.SendAsync("GET", $"/api/v2/machine-policies/{bystander}")).Data["name"]!.GetValue<string>().ShouldNotBe("renamed", "an id in the body must never redirect a canonical update");
    }

    [Theory]
    [InlineData("GET", "/api/machine-policies/987654", null, "GET", "/api/v2/machine-policies/987654", null)]
    [InlineData("POST", "/api/machine-policies/save", "{\"machinePolicy\":{\"id\":987654,\"name\":\"m\",\"spaceId\":1}}", "PUT", "/api/v2/machine-policies/987654", "{\"machinePolicy\":{\"name\":\"m\",\"spaceId\":1}}")]
    [InlineData("POST", "/api/machine-policies/delete", "{\"id\":987654}", "DELETE", "/api/v2/machine-policies/987654", null)]
    public async Task MissingPolicy_LegacyAnswersHttp200WithCode500_CanonicalAnswersHttp404(string legacyMethod, string legacyPath, string legacyBody, string canonicalMethod, string canonicalPath, string canonicalBody)
    {
        var legacy = await _owner.SendAsync(legacyMethod, legacyPath, legacyBody);
        var canonical = await _owner.SendAsync(canonicalMethod, canonicalPath, canonicalBody);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Code.ShouldBe(500, "the legacy route keeps the code it always answered");
        canonical.Status.ShouldBe(HttpStatusCode.NotFound);
        canonical.Body["msg"]!.GetValue<string>().ShouldBe(legacy.Body["msg"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("POST", "/api/v2/machine-policies")]
    [InlineData("PUT", "/api/v2/machine-policies/1")]
    public async Task WriteWithoutAPolicy_IsRefused_NeverAnUnhandledError(string method, string path)
    {
        var response = await _owner.SendAsync(method, path, new { });

        response.Status.ShouldBe(HttpStatusCode.Forbidden, "a policy write takes its space from the policy, so one without a policy names no space and is refused before it runs");
        response.Code.ShouldBe(403);
    }

    [Theory]
    [InlineData("POST", "/api/machine-policies/save", "POST", "/api/v2/machine-policies")]
    [InlineData("POST", "/api/machine-policies/delete", "DELETE", "/api/v2/machine-policies/987654")]
    public async Task PermissionDenied_LegacyAnswersHttp200_CanonicalAnswersHttp403_WithTheSameEnvelope(string legacyMethod, string legacyPath, string canonicalMethod, string canonicalPath)
    {
        object body = legacyPath.EndsWith("save") ? new { machinePolicy = new { name = "denied", spaceId = SpaceId } } : new { id = Missing };

        var legacy = await _viewer.SendAsync(legacyMethod, legacyPath, body);
        var canonical = await _viewer.SendAsync(canonicalMethod, canonicalPath, canonicalMethod == "DELETE" ? null : body);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Code.ShouldBe(403);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData("GET", "/api/machine-policies/list", "/api/v2/machine-policies")]
    [InlineData("GET", "/api/machine-policies/1", "/api/v2/machine-policies/1")]
    public async Task LegacyRoutes_AdvertiseDeprecationAndTheirSuccessor(string method, string path, string successorPath)
    {
        var legacy = await _owner.SendAsync(method, path);
        var canonical = await _owner.SendAsync(method, successorPath);

        legacy.Header("Deprecation").ShouldBe(DeprecationSince20261201);
        legacy.Header("Link").ShouldBe($"<{successorPath}>; rel=\"successor-version\"");
        canonical.Header("Deprecation").ShouldBeNull();
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static string WithoutId(InfrastructureAnswer answer)
    {
        var clone = answer.Body.DeepClone();

        clone["data"]!.AsObject().Remove("id");

        return clone.ToJsonString();
    }

    private async Task<int> CreateAsync(int spaceId) => (await _owner.SendAsync("POST", "/api/v2/machine-policies", new { machinePolicy = new { name = $"policy-e2e-{Guid.NewGuid():N}", spaceId } })).Data["id"]!.GetValue<int>();

    private async Task<int> SeedMachineAsync(int spaceId)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var machine = new Machine { Name = $"machine-{suffix}", Slug = $"machine-{suffix}", Roles = "[]", EnvironmentIds = "[]", SpaceId = spaceId, Endpoint = $$"""{"CommunicationStyle":"TentaclePolling","SubscriptionId":"sub-{{suffix}}","Thumbprint":"THUMB-{{suffix}}"}""" };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(machine).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
        });

        return machine.Id;
    }
}
