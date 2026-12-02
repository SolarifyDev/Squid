using System.Net;
using System.Net.Http;
using Shouldly;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: DeploymentController's canonical routes over HTTP through the real API host (authentication, MVC conventions and filters,
/// the Mediator pipeline with space membership, authorization, role scopes and validation) on a TestServer over a real, isolated Postgres
/// database and Redis, deploying a real release created through the API to a lifecycle-allowed environment, by JWT and by API key. The
/// queued task is not run (the job server is removed). Proves a deployment answers 201 with a Location to it and still carries the task id,
/// the preview reads by GET with the legacy body, the real statuses (400, 403, 404, 500 for a rollback with no prior success), that the
/// URL's id wins, and that only legacy routes advertise their successor.
/// </summary>
[Trait("Category", "E2E")]
public class DeploymentCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<DeploymentCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const string DeprecationSince20261201 = "@1796083200";

    private readonly ApiHostE2EFixture<DeploymentCanonicalRoutesE2ETests> _fixture;
    private readonly DeliveryApi _api;

    private DeliveryCaller _owner;
    private DeliveryCaller _viewer;
    private DeliveryWorld _world;
    private int _releaseId;

    public DeploymentCanonicalRoutesE2ETests(ApiHostE2EFixture<DeploymentCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
        _api = new DeliveryApi(fixture.Client);
    }

    public async Task InitializeAsync()
    {
        _owner = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
        _viewer = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, 1);
        _world = await DeliverySeed.CreateAsync(_fixture, $"dep-{Guid.NewGuid():N}");

        var release = await _api.PostAsync(_owner, "/api/v2/releases", new { version = "1.0.0", projectId = _world.ProjectId, channelId = _world.ChannelId });

        _releaseId = release.Data!["id"]!.GetValue<int>();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task Create_Answers201_WithTheTaskId_AndALocationThatReadsTheDeployment_AsTheLegacyReadShowsIt(Credential credential)
    {
        var created = await _api.SendAsync(_owner, credential, 1, HttpMethod.Post, "/api/v2/deployments", new { releaseId = _releaseId, environmentId = _world.EnvironmentId });
        var id = created.Data!["deployment"]!["id"]!.GetValue<int>();

        var location = await _api.SendAsync(_owner, credential, 1, HttpMethod.Get, created.Header("Location"));
        var legacy = await _api.GetAsync(_owner, $"/api/deployments/{id}");

        created.Status.ShouldBe(HttpStatusCode.Created);
        created.Header("Location").ShouldBe($"/api/v2/deployments/{id}");
        created.Data!["taskId"]!.GetValue<int>().ShouldBe(created.Data!["deployment"]!["taskId"]!.GetValue<int>());
        created.Data!["taskId"]!.GetValue<int>().ShouldBeGreaterThan(0);
        location.Status.ShouldBe(HttpStatusCode.OK);
        location.Raw.ShouldBe(legacy.Raw);
    }

    [Fact]
    public async Task Read_TheRouteIdWins_OverTheQueryId_AndKeepsVerboseAndTail()
    {
        var first = await DeployAsync();
        var second = await DeployAsync();

        var canonical = await _api.GetAsync(_owner, $"/api/v2/deployments/{first}?id={second}&verbose=true&tail=5");
        var legacy = await _api.GetAsync(_owner, $"/api/deployments/{first}?verbose=true&tail=5");

        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Preview_ReadsByGetWithFlatQueryNames_WithTheLegacyBody(bool releaseExists)
    {
        var releaseId = releaseExists ? _releaseId : 987654;

        var canonical = await _api.GetAsync(_owner, $"/api/v2/deployments/preview?releaseId={releaseId}&environmentId={_world.EnvironmentId}");
        var legacy = await _api.PostAsync(_owner, "/api/deployments/preview", new { deploymentRequestPayload = new { releaseId, environmentId = _world.EnvironmentId } });

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Raw.ShouldBe(legacy.Raw);
        canonical.Body!["canDeploy"]!.GetValue<bool>().ShouldBe(releaseExists);
    }

    [Fact]
    public async Task Preview_BindsListsFromRepeatedQueryKeys()
    {
        var canonical = await _api.GetAsync(_owner, $"/api/v2/deployments/preview?releaseId={_releaseId}&environmentId={_world.EnvironmentId}&specificMachineIds=987654&specificMachineIds=987655&excludedMachineIds=987656&skipActionIds=987657");
        var legacy = await _api.PostAsync(_owner, "/api/deployments/preview", new { deploymentRequestPayload = new { releaseId = _releaseId, environmentId = _world.EnvironmentId, specificMachineIds = new[] { 987654, 987655 }, excludedMachineIds = new[] { 987656 }, skipActionIds = new[] { 987657 } } });
        var withoutLists = await _api.GetAsync(_owner, $"/api/v2/deployments/preview?releaseId={_releaseId}&environmentId={_world.EnvironmentId}");

        canonical.Raw.ShouldBe(legacy.Raw);
        canonical.Raw.ShouldNotBe(withoutLists.Raw, "the machine and action ids must reach the preview, or the comparison proves nothing");
    }

    [Theory]
    [InlineData("GET", "/api/v2/deployments/987654", null, HttpStatusCode.NotFound)]
    [InlineData("POST", "/api/v2/deployments", "missing-release", HttpStatusCode.BadRequest)]
    [InlineData("POST", "/api/v2/deployments/rollbacks", "rollback", HttpStatusCode.InternalServerError)]
    public async Task Failures_AnswerTheEnvelopeCode(string method, string path, string body, HttpStatusCode expected)
    {
        object payload = body switch
        {
            "missing-release" => new { releaseId = 987654, environmentId = _world.EnvironmentId },
            "rollback" => new { projectId = _world.ProjectId, environmentId = _world.EnvironmentId },
            _ => null
        };

        var response = await _api.SendAsync(_owner, Credential.Jwt, 1, new HttpMethod(method), path, payload);

        response.Status.ShouldBe(expected);
        response.Code.ShouldBe((int)expected);
    }

    [Theory]
    [InlineData("/api/v2/deployments", false)]
    [InlineData("/api/v2/deployments/rollbacks", true)]
    public async Task PermissionDenied_Answers403(string path, bool rollback)
    {
        object body = rollback ? new { projectId = _world.ProjectId, environmentId = _world.EnvironmentId } : new { releaseId = _releaseId, environmentId = _world.EnvironmentId };

        var response = await _api.SendAsync(_viewer, Credential.ApiKey, 1, HttpMethod.Post, path, body);

        response.Status.ShouldBe(HttpStatusCode.Forbidden);
        response.Body!["missingPermission"]!.GetValue<string>().ShouldBe("DeploymentCreate");
    }

    [Fact]
    public async Task ReadingADeploymentOutsideTheCallersProjectScope_IsRefused()
    {
        var scoped = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, 1, 987654);

        var response = await _api.GetAsync(scoped, $"/api/v2/deployments/{await DeployAsync()}");

        response.Status.ShouldBe(HttpStatusCode.Forbidden, "a caller scoped to another project cannot read this project's deployment");
    }

    [Theory]
    [InlineData("POST", "/api/deployments/preview", true, "/api/v2/deployments/preview")]
    [InlineData("GET", "/api/deployments/{0}", true, "/api/v2/deployments/{0}")]
    [InlineData("GET", "/api/v2/deployments/{0}", false, null)]
    public async Task OnlyLegacyRoutes_AdvertiseDeprecationAndTheirSuccessor(string method, string path, bool legacy, string successor)
    {
        var id = await DeployAsync();
        var body = method == "POST" ? new { deploymentRequestPayload = new { releaseId = _releaseId, environmentId = _world.EnvironmentId } } : null;

        var response = await _api.SendAsync(_owner, Credential.Jwt, 1, new HttpMethod(method), string.Format(path, id), body);

        response.Header("Deprecation").ShouldBe(legacy ? DeprecationSince20261201 : null);
        response.Header("Link").ShouldBe(legacy ? $"<{string.Format(successor, id)}>; rel=\"successor-version\"" : null);
    }

    private async Task<int> DeployAsync()
    {
        var created = await _api.PostAsync(_owner, "/api/v2/deployments", new { releaseId = _releaseId, environmentId = _world.EnvironmentId });

        return created.Data!["deployment"]!["id"]!.GetValue<int>();
    }
}
