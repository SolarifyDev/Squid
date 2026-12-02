using System.Net;
using System.Net.Http;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Enums.Deployments;
using Squid.Message.Requests;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: InterruptionController's canonical routes over HTTP through the real API host (authentication, MVC conventions and
/// filters, the Mediator pipeline with space membership, authorization — including the interruption authorization service — and validation)
/// on a TestServer over a real, isolated Postgres database and Redis, against manual interventions raised on the task a real deployment
/// queued, by JWT and by API key. Proves the paged list shows what the legacy list shows and keeps to the request space, that taking
/// responsibility and submitting act on the interruption the URL names, and the real statuses (400, 403, 404).
/// </summary>
[Trait("Category", "E2E")]
public class InterruptionCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<InterruptionCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const string DeprecationSince20261201 = "@1796083200";

    private readonly ApiHostE2EFixture<InterruptionCanonicalRoutesE2ETests> _fixture;
    private readonly DeliveryApi _api;

    private DeliveryCaller _owner;
    private DeliveryCaller _viewer;
    private int _taskId;
    private int _deploymentId;

    public InterruptionCanonicalRoutesE2ETests(ApiHostE2EFixture<InterruptionCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
        _api = new DeliveryApi(fixture.Client);
    }

    public async Task InitializeAsync()
    {
        _owner = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
        _viewer = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, 1);

        var world = await DeliverySeed.CreateAsync(_fixture, $"int-{Guid.NewGuid():N}");
        var release = await _api.PostAsync(_owner, "/api/v2/releases", new { version = "1.0.0", projectId = world.ProjectId, channelId = world.ChannelId });
        var deployment = await _api.PostAsync(_owner, "/api/v2/deployments", new { releaseId = release.Data!["id"]!.GetValue<int>(), environmentId = world.EnvironmentId });

        _taskId = deployment.Data!["taskId"]!.GetValue<int>();
        _deploymentId = deployment.Data!["deployment"]!["id"]!.GetValue<int>();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task List_PagesThePendingInterruptionsTheLegacyListShows(Credential credential)
    {
        await RaiseAsync(spaceId: 1);
        await RaiseAsync(spaceId: 1);

        var legacy = await _api.SendAsync(_owner, credential, 1, HttpMethod.Get, $"/api/tasks/{_taskId}/interruptions");
        var canonical = await _api.SendAsync(_owner, credential, 1, HttpMethod.Get, $"/api/v2/tasks/{_taskId}/interruptions?take={PagedRequest.MaxTake}");
        var page = await _api.SendAsync(_owner, credential, 1, HttpMethod.Get, $"/api/v2/tasks/{_taskId}/interruptions?skip=1&take=1");

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Data!["items"]!.ToJsonString().ShouldBe(legacy.Body!["interruptions"]!.ToJsonString());
        canonical.Data!["totalCount"]!.GetValue<int>().ShouldBe(legacy.Body!["interruptions"]!.AsArray().Count);
        page.Data!["items"]!.AsArray().Single()!["id"]!.GetValue<int>().ShouldBe(legacy.Body!["interruptions"]![1]!["id"]!.GetValue<int>());
    }

    [Fact]
    public async Task List_ShowsOnlyTheRequestSpace()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var caller = new DeliveryCaller(await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, 1, spaceB), null);
        var inA = await RaiseAsync(spaceId: 1);
        var inB = await RaiseAsync(spaceId: spaceB);

        var listedInA = await ListIdsAsync(caller, 1);
        var listedInB = await ListIdsAsync(caller, spaceB);

        listedInA.ShouldContain(inA);
        listedInA.ShouldNotContain(inB);
        listedInB.ShouldBe([inB]);
    }

    [Fact]
    public async Task Responsibility_IsTakenOnTheInterruptionTheUrlNames()
    {
        var target = await RaiseAsync(spaceId: 1);
        var bystander = await RaiseAsync(spaceId: 1);

        var response = await _api.PostAsync(_owner, $"/api/v2/interruptions/{target}/responsibility", new { interruptionId = bystander, userId = "canonical-user" });
        var interruptions = await ListAsync(_owner, 1);

        response.Status.ShouldBe(HttpStatusCode.OK);
        ResponsibleUserOf(interruptions, target).ShouldBe("canonical-user");
        ResponsibleUserOf(interruptions, bystander).ShouldBeNull();
    }

    [Fact]
    public async Task Submission_ResolvesTheInterruptionTheUrlNames()
    {
        var target = await RaiseAsync(spaceId: 1);
        var bystander = await RaiseAsync(spaceId: 1);

        var response = await _api.PostAsync(_owner, $"/api/v2/interruptions/{target}/submission", new { interruptionId = bystander, values = new Dictionary<string, string> { ["Result"] = "Abort" } });
        var pending = await ListIdsAsync(_owner, 1);

        response.Status.ShouldBe(HttpStatusCode.OK);
        pending.ShouldNotContain(target);
        pending.ShouldContain(bystander);
    }

    [Theory]
    [InlineData("responsibility")]
    [InlineData("submission")]
    public async Task MissingInterruption_Answers404(string action)
    {
        var response = await _api.PostAsync(_owner, $"/api/v2/interruptions/987654/{action}", new { values = new Dictionary<string, string>() });

        response.Status.ShouldBe(HttpStatusCode.NotFound);
        response.Body!["msg"]!.GetValue<string>().ShouldBe("DeploymentInterruption 987654 not found");
    }

    [Theory]
    [InlineData("responsibility")]
    [InlineData("submission")]
    public async Task PermissionDenied_Answers403(string action)
    {
        var id = await RaiseAsync(spaceId: 1);

        var response = await _api.SendAsync(_viewer, Credential.ApiKey, 1, HttpMethod.Post, $"/api/v2/interruptions/{id}/{action}", new { values = new Dictionary<string, string>() });

        response.Status.ShouldBe(HttpStatusCode.Forbidden);
        response.Body!["missingPermission"]!.GetValue<string>().ShouldBe("InterruptionSubmit");
    }

    [Fact]
    public async Task List_InvalidPaging_Answers400()
    {
        var response = await _api.GetAsync(_owner, $"/api/v2/tasks/{_taskId}/interruptions?take=0");

        response.Status.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("GET", "/api/tasks/{0}/interruptions", true, "/api/v2/tasks/{0}/interruptions")]
    [InlineData("PUT", "/api/interruptions/987654/responsible", true, "/api/v2/interruptions/987654/responsibility")]
    [InlineData("POST", "/api/interruptions/987654/submit", true, "/api/v2/interruptions/987654/submission")]
    [InlineData("GET", "/api/v2/tasks/{0}/interruptions", false, null)]
    public async Task OnlyLegacyRoutes_AdvertiseDeprecationAndTheirSuccessor(string method, string path, bool legacy, string successor)
    {
        var body = method == "GET" ? null : new { values = new Dictionary<string, string>() };

        var response = await _api.SendAsync(_owner, Credential.Jwt, 1, new HttpMethod(method), string.Format(path, _taskId), body);

        response.Header("Deprecation").ShouldBe(legacy ? DeprecationSince20261201 : null);
        response.Header("Link").ShouldBe(legacy ? $"<{string.Format(successor, _taskId)}>; rel=\"successor-version\"" : null);
    }

    private static string ResponsibleUserOf(System.Text.Json.Nodes.JsonArray interruptions, int id) => interruptions.Single(n => n!["id"]!.GetValue<int>() == id)!["responsibleUserId"]?.GetValue<string>();

    private async Task<System.Text.Json.Nodes.JsonArray> ListAsync(DeliveryCaller caller, int spaceId)
    {
        var response = await _api.GetAsync(caller, $"/api/v2/tasks/{_taskId}/interruptions?take={PagedRequest.MaxTake}", spaceId);

        return response.Data!["items"]!.AsArray();
    }

    private async Task<List<int>> ListIdsAsync(DeliveryCaller caller, int spaceId) => (await ListAsync(caller, spaceId)).Select(n => n!["id"]!.GetValue<int>()).ToList();

    private async Task<int> RaiseAsync(int spaceId)
    {
        var interruption = new DeploymentInterruption { ServerTaskId = _taskId, DeploymentId = _deploymentId, InterruptionType = InterruptionType.ManualIntervention, StepName = "step", ActionName = $"action-{Guid.NewGuid():N}", MachineName = string.Empty, SpaceId = spaceId };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(interruption).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
        });

        return interruption.Id;
    }
}
