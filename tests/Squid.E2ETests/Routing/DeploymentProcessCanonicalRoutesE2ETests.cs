using System.Net;
using System.Net.Http;
using Shouldly;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.Process;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: DeploymentProcessController's canonical and legacy routes over HTTP through the real API host (JWT and API-key
/// authentication, MVC conventions and filters, the Mediator pipeline with space membership, authorization, role scopes and validation) on a
/// TestServer over a real, isolated Postgres database, with callers holding real built-in roles through teams. Package references are read
/// through the project, so their canonical route lives under <c>api/v2/projects/{projectId}</c>. The process routes only read, so no outcome
/// is a create or a conflict.
/// </summary>
[Trait("Category", "E2E")]
public class DeploymentProcessCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<DeploymentProcessCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const string Base = "/api/v2/deployment-processes";
    private const int Missing = 987654;

    private readonly ApiHostE2EFixture<DeploymentProcessCanonicalRoutesE2ETests> _fixture;

    private RoutingCaller _owner;
    private PinnedProject _project;

    public DeploymentProcessCanonicalRoutesE2ETests(ApiHostE2EFixture<DeploymentProcessCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _project = await PinnedProject.CreateAsync(_fixture, _owner.Jwt, $"processes-{Guid.NewGuid():N}");

        await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{_project.ProcessId}/steps", new { step = new { name = "listed", stepType = "Action", condition = "Success", startTrigger = "StartAfterPrevious", packageRequirement = "LetSquidDecide" } });
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task List_PagesTheSameProcessesTheLegacyListShows(Credential credential)
    {
        var legacy = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"/api/deployment-processes/list?projectId={_project.ProjectId}&spaceId=1&pageIndex=1&pageSize=500");
        var canonical = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}?projectId={_project.ProjectId}&take=500");

        canonical.Status.ShouldBe(HttpStatusCode.OK, canonical.Raw);
        canonical.Data!["items"]!.ToJsonString().ShouldBe(legacy.Data!["deploymentProcesses"]!.ToJsonString());
        canonical.Data!["totalCount"]!.GetValue<int>().ShouldBe(legacy.Data!["count"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task Read_AnswersTheLegacyBody_AndAMissingProcessIsNotFound(Credential credential)
    {
        var legacy = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"/api/deployment-processes/detail/{_project.ProcessId}");
        var canonical = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}/{_project.ProcessId}");
        var missing = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}/{Missing}");
        var legacyMissing = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"/api/deployment-processes/detail/{Missing}");

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Raw.ShouldBe(legacy.Raw);
        missing.Status.ShouldBe(HttpStatusCode.NotFound, missing.Raw);
        legacyMissing.Status.ShouldBe(HttpStatusCode.OK);
        legacyMissing.Code.ShouldBe(500);
        missing.WithoutStatus().ShouldBe(legacyMissing.WithoutStatus());
    }

    [Theory]
    [InlineData(Credential.Jwt, "")]
    [InlineData(Credential.ApiKey, "")]
    [InlineData(Credential.Jwt, "?channelId=987654")]
    public async Task PackageReferences_AreReadUnderTheProject_AsTheLegacyRouteReadsThem(Credential credential, string query)
    {
        var legacy = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"/api/deployment-processes/{_project.ProjectId}/package-references{query}");
        var canonical = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"/api/v2/projects/{_project.ProjectId}/package-references{query}");

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Fact]
    public async Task OutOfScopeProcess_LegacyAnswersHttp200_CanonicalAnswers403_WithTheSameEnvelope()
    {
        var other = await PinnedProject.CreateAsync(_fixture, _owner.Jwt, $"other-{Guid.NewGuid():N}");
        var scoped = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [_project.ProjectId], 1);

        var legacy = await scoped.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/deployment-processes/detail/{other.ProcessId}");
        var canonical = await scoped.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{other.ProcessId}");

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Code.ShouldBe(403);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Fact]
    public async Task List_WithAnInvalidPage_IsABadRequest()
    {
        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}?take=501");

        answer.Status.ShouldBe(HttpStatusCode.BadRequest, answer.Raw);
    }

    [Fact]
    public async Task EveryLegacyRoute_AdvertisesDeprecationAndItsSuccessor()
    {
        var routes = new[] { ("/api/deployment-processes/list", Base), ($"/api/deployment-processes/detail/{_project.ProcessId}", $"{Base}/{_project.ProcessId}"), ($"/api/deployment-processes/{_project.ProjectId}/package-references", $"/api/v2/projects/{_project.ProjectId}/package-references") };

        foreach (var (path, successor) in routes)
        {
            var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, path);

            answer.Status.ShouldBe(HttpStatusCode.OK);
            answer.Header("Deprecation").ShouldBe("@1796083200", path);
            answer.Header("Link").ShouldBe($"<{successor}>; rel=\"successor-version\"", path);
        }
    }

    [Fact]
    public async Task CanonicalList_ShowsOnlyTheRequestSpace()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var caller = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1, spaceB);

        (await SpaceIsolation.ViolationsAsync(_fixture.Client, caller.Jwt, new SpaceScopedList(Base, CreateInSpaceAsync), (1, spaceB))).ShouldBeEmpty();
    }

    [Fact]
    public async Task CanonicalList_ShowsAProjectScopedCallerOnlyTheProcessesOfItsProjects()
    {
        var other = await PinnedProject.CreateAsync(_fixture, _owner.Jwt, $"other-{Guid.NewGuid():N}");
        var scoped = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [_project.ProjectId], 1);

        var answer = await scoped.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}?take=500");
        var ids = answer.Data!["items"]!.AsArray().Select(p => p!["id"]!.GetValue<int>()).ToList();

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        ids.ShouldBe([_project.ProcessId]);
        ids.ShouldNotContain(other.ProcessId);
    }

    private async Task<int> CreateInSpaceAsync(int spaceId)
    {
        var process = new DeploymentProcess { ProjectId = _project.ProjectId, SpaceId = spaceId, Version = 1 };

        await _fixture.Run<IDeploymentProcessDataProvider>(provider => provider.AddDeploymentProcessAsync(process));

        return process.Id;
    }
}
