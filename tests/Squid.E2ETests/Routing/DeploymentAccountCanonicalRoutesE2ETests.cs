using System.Net;
using Shouldly;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.Account;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: DeploymentAccountController's legacy and canonical routes over HTTP through the real API host (authentication by JWT and
/// by API key, MVC conventions and filters, the Mediator pipeline with space membership, authorization and validation) on a TestServer over
/// a real, isolated Postgres database with at-rest encryption of credentials. Covers create with 201 and a resolving Location, same bodies
/// on corresponding routes, real statuses (201/403/404) against legacy HTTP 200, route ids a body or query cannot redirect, responses that
/// never carry a secret, an update that leaves a blank secret as stored, connection tests of an account type proven only by its targets
/// (so nothing is sent to an external system and the canonical twin sends exactly what the legacy route sends), two-space list isolation,
/// and the deprecation headers of legacy routes with a successor.
/// </summary>
[Trait("Category", "E2E")]
public class DeploymentAccountCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<DeploymentAccountCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const int SpaceId = 1;
    private const int Missing = 987654;
    private const string Secret = "account-e2e-secret";
    private const string DeprecationSince20261201 = "@1796083200";

    private readonly ApiHostE2EFixture<DeploymentAccountCanonicalRoutesE2ETests> _fixture;

    private InfrastructureApi _owner;
    private InfrastructureApi _viewer;

    public DeploymentAccountCanonicalRoutesE2ETests(ApiHostE2EFixture<DeploymentAccountCanonicalRoutesE2ETests> fixture)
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
    public async Task Create_Answers201_WithALocationThatReadsTheAccount_AndNoSecret(bool useApiKey)
    {
        var api = useApiKey ? _owner.WithApiKey() : _owner;

        var created = await api.SendAsync("POST", "/api/v2/deployment-accounts", AccountBody(UniqueName()));
        var location = created.Header("Location") ?? created.Headers.Location?.ToString();
        var read = await api.SendAsync("GET", location!);

        created.Status.ShouldBe(HttpStatusCode.Created);
        created.Code.ShouldBe(201);
        location.ShouldBe($"/api/v2/deployment-accounts/{created.Data["deploymentAccount"]!["id"]}");
        read.Status.ShouldBe(HttpStatusCode.OK);
        read.Data!.ToJsonString().ShouldBe(created.Data["deploymentAccount"]!.ToJsonString());
        created.Raw.ShouldNotContain(Secret);
        read.Data["credentials"]!["passwordHasValue"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task Create_LegacyAndCanonical_AnswerTheSameEnvelope_ApartFromTheCreatedAccountAndTheStatus()
    {
        var legacy = await _owner.SendAsync("POST", "/api/deployment-accounts/create", AccountBody("same-shape"));
        var canonical = await _owner.SendAsync("POST", "/api/v2/deployment-accounts", AccountBody("same-shape"));

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.Created);
        WithoutIdentity(canonical).ShouldBe(WithoutIdentity(legacy).Replace("\"code\":200", "\"code\":201"));
    }

    [Fact]
    public async Task List_CanonicalPagesTheSameAccountsTheLegacyListShows()
    {
        await CreateAsync();
        await CreateAsync();

        var legacy = await _owner.SendAsync("GET", "/api/deployment-accounts/list?pageIndex=1&pageSize=500");
        var canonical = await _owner.SendAsync("GET", "/api/v2/deployment-accounts?take=500");

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Data["items"]!.AsArray().Select(a => a!.ToJsonString()).ShouldBe(legacy.Data["deploymentAccounts"]!.AsArray().OrderBy(a => a!["name"]!.GetValue<string>(), StringComparer.Ordinal).ThenBy(a => a!["id"]!.GetValue<int>()).Select(a => a!.ToJsonString()));
        canonical.Data["totalCount"]!.GetValue<int>().ShouldBe(legacy.Data["count"]!.GetValue<int>());
        canonical.Raw.ShouldNotContain(Secret);
    }

    [Fact]
    public async Task Get_IsNotFound_ForAMissingAccountOrOneOfAnotherSpace()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var foreign = await CreateInSpaceAsync(spaceB);

        (await _owner.SendAsync("GET", $"/api/v2/deployment-accounts/{Missing}")).Status.ShouldBe(HttpStatusCode.NotFound);
        (await _owner.SendAsync("GET", $"/api/v2/deployment-accounts/{foreign}")).Status.ShouldBe(HttpStatusCode.NotFound, "an account of another space is not found in this one");
    }

    [Fact]
    public async Task Update_TheRouteIdWins_AndABlankSecretKeepsTheStoredOne()
    {
        var target = await CreateAsync();
        var bystander = await CreateAsync();

        var response = await _owner.SendAsync("PUT", $"/api/v2/deployment-accounts/{target}", new { id = bystander, spaceId = SpaceId, name = "renamed", credentials = new { username = "user-2", password = "" } });

        response.Status.ShouldBe(HttpStatusCode.OK);
        response.Data["deploymentAccount"]!["id"]!.GetValue<int>().ShouldBe(target);
        (await StoredCredentialsAsync(target)).ShouldContain(Secret, Case.Sensitive, "a blank secret keeps the stored one");
        (await StoredCredentialsAsync(target)).ShouldContain("user-2");
        (await _owner.SendAsync("GET", $"/api/v2/deployment-accounts/{bystander}")).Data["name"]!.GetValue<string>().ShouldNotBe("renamed", "an id in the body must never redirect a canonical update");
    }

    [Theory]
    [InlineData("POST", "/api/deployment-accounts/update", "{\"id\":987654,\"spaceId\":1,\"name\":\"missing\"}", "PUT", "/api/v2/deployment-accounts/987654", "{\"spaceId\":1,\"name\":\"missing\"}", 500)]
    [InlineData("POST", "/api/deployment-accounts/987654/test", "{\"spaceId\":1}", "POST", "/api/v2/deployment-accounts/987654/connection-tests", "{\"spaceId\":1}", 404)]
    public async Task MissingAccount_LegacyAnswersHttp200_CanonicalAnswersHttp404(string legacyMethod, string legacyPath, string legacyBody, string canonicalMethod, string canonicalPath, string canonicalBody, int legacyCode)
    {
        var legacy = await _owner.SendAsync(legacyMethod, legacyPath, legacyBody);
        var canonical = await _owner.SendAsync(canonicalMethod, canonicalPath, canonicalBody);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Code.ShouldBe(legacyCode, "the legacy route keeps the code it always answered");
        canonical.Status.ShouldBe(HttpStatusCode.NotFound);
        canonical.Code.ShouldBe(404);
        canonical.Body["msg"]!.GetValue<string>().ShouldBe(legacy.Body["msg"]!.GetValue<string>());
    }

    [Fact]
    public async Task Delete_OfAnUnknownId_IsNotFound_AndTheRouteIdWinsOverQueryAndBody()
    {
        var target = await CreateAsync();
        var bystander = await CreateAsync();

        var unknown = await _owner.SendAsync("DELETE", $"/api/v2/deployment-accounts/{Missing}");
        var deleted = await _owner.SendAsync("DELETE", $"/api/v2/deployment-accounts/{target}?ids={bystander}", new { ids = new[] { bystander } });

        unknown.Status.ShouldBe(HttpStatusCode.NotFound);
        deleted.Status.ShouldBe(HttpStatusCode.OK);
        (await _owner.SendAsync("GET", $"/api/v2/deployment-accounts/{target}")).Status.ShouldBe(HttpStatusCode.NotFound);
        (await _owner.SendAsync("GET", $"/api/v2/deployment-accounts/{bystander}")).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/api/deployment-accounts/test", "/api/v2/deployment-accounts/connection-tests")]
    [InlineData("/api/deployment-accounts/{0}/test", "/api/v2/deployment-accounts/{0}/connection-tests")]
    public async Task ConnectionTests_CanonicalAnswersExactlyWhatTheLegacyRouteAnswers(string legacyTemplate, string canonicalTemplate)
    {
        var accountId = await CreateAsync();
        var body = new { spaceId = SpaceId, accountType = 1, credentials = new { username = "u", password = "p" } };

        var legacy = await _owner.SendAsync("POST", string.Format(legacyTemplate, accountId), body);
        var canonical = await _owner.SendAsync("POST", string.Format(canonicalTemplate, accountId), body);

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData("POST", "/api/deployment-accounts/create", "POST", "/api/v2/deployment-accounts")]
    [InlineData("POST", "/api/deployment-accounts/delete", "DELETE", "/api/v2/deployment-accounts/987654")]
    public async Task PermissionDenied_LegacyAnswersHttp200_CanonicalAnswersHttp403_WithTheSameEnvelope(string legacyMethod, string legacyPath, string canonicalMethod, string canonicalPath)
    {
        object body = legacyPath.EndsWith("create") ? AccountBody("denied") : new { ids = new[] { Missing } };

        var legacy = await _viewer.SendAsync(legacyMethod, legacyPath, body);
        var canonical = await _viewer.SendAsync(canonicalMethod, canonicalPath, canonicalMethod == "DELETE" ? null : body);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Code.ShouldBe(403);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData("GET", "/api/deployment-accounts/list", "/api/v2/deployment-accounts")]
    [InlineData("POST", "/api/deployment-accounts/{0}/test", "/api/v2/deployment-accounts/{0}/connection-tests")]
    [InlineData("POST", "/api/deployment-accounts/{0}/test-targets", null)]
    public async Task LegacyRoutes_AdvertiseTheirSuccessor_TestTargetsHasNone(string method, string legacyTemplate, string successorTemplate)
    {
        var accountId = await CreateAsync();

        var legacy = await _owner.SendAsync(method, string.Format(legacyTemplate, accountId), method == "POST" ? new { spaceId = SpaceId } : null);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Header("Deprecation").ShouldBe(successorTemplate == null ? null : DeprecationSince20261201);
        legacy.Header("Link").ShouldBe(successorTemplate == null ? null : $"<{string.Format(successorTemplate, accountId)}>; rel=\"successor-version\"");
    }

    [Fact]
    public async Task CanonicalList_ShowsOnlyTheRequestSpace()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var jwt = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, SpaceId, spaceB);

        var violations = await SpaceIsolation.ViolationsAsync(_fixture.Client, jwt, new SpaceScopedList("/api/v2/deployment-accounts", CreateInSpaceAsync), (SpaceId, spaceB));

        violations.ShouldBeEmpty();
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static string UniqueName() => $"account-e2e-{Guid.NewGuid():N}";

    private static object AccountBody(string name, int spaceId = SpaceId) => new { spaceId, name, accountType = 1, credentials = new { username = "user", password = Secret } };

    private static string WithoutIdentity(InfrastructureAnswer answer)
    {
        var clone = answer.Body.DeepClone();

        clone["data"]!["deploymentAccount"]!.AsObject().Remove("id");
        clone["data"]!["deploymentAccount"]!.AsObject().Remove("slug");

        return clone.ToJsonString();
    }

    private async Task<int> CreateAsync() => (await _owner.SendAsync("POST", "/api/v2/deployment-accounts", AccountBody(UniqueName()))).Data["deploymentAccount"]!["id"]!.GetValue<int>();

    private async Task<int> CreateInSpaceAsync(int spaceId)
    {
        var account = await _fixture.Run<IDeploymentAccountDataProvider, Squid.Core.Persistence.Entities.Deployments.DeploymentAccount>(provider => provider.AddAccountAsync(new Squid.Core.Persistence.Entities.Deployments.DeploymentAccount { Name = UniqueName(), Slug = UniqueName(), SpaceId = spaceId, AccountType = Squid.Message.Enums.AccountType.UsernamePassword, Credentials = """{"Username":"u","Password":"p"}""" }));

        return account.Id;
    }

    private Task<string> StoredCredentialsAsync(int accountId) => _fixture.Run<IDeploymentAccountDataProvider, string>(async provider => (await provider.GetAccountByIdAsync(accountId).ConfigureAwait(false)).Credentials);
}
