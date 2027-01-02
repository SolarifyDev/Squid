using System.Net;
using System.Net.Http;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.Variables;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Enums;
using Squid.Message.Enums.Events;
using Squid.Message.Requests;
using Xunit;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: ReleaseController's canonical routes over HTTP through the real API host (Program host builder + Startup: authentication,
/// MVC conventions and filters, the Mediator pipeline with space membership, authorization, role scopes and validation) on a TestServer over
/// a real, isolated Postgres database and Redis, with users holding real built-in roles, by JWT and by API key. Proves the canonical answers
/// (201 + Location, 400, 403, 404), that they carry the legacy routes' bodies, that the URL's id wins, that the list keeps to the request
/// space and the caller's project scope, and that only legacy routes advertise their successor.
/// </summary>
[Trait("Category", "E2E")]
public class ReleaseCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<ReleaseCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const string DeprecationSince20261201 = "@1796083200";

    private readonly ApiHostE2EFixture<ReleaseCanonicalRoutesE2ETests> _fixture;
    private readonly DeliveryApi _api;

    private DeliveryCaller _owner;
    private DeliveryCaller _viewer;
    private DeliveryWorld _world;

    public ReleaseCanonicalRoutesE2ETests(ApiHostE2EFixture<ReleaseCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
        _api = new DeliveryApi(fixture.Client);
    }

    public async Task InitializeAsync()
    {
        _owner = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
        _viewer = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, 1);
        _world = await DeliverySeed.CreateAsync(_fixture, $"rel-{Guid.NewGuid():N}");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task Create_Answers201_WithALocationThatReadsTheRelease_AsTheLegacyReadShowsIt(Credential credential)
    {
        var created = await _api.SendAsync(_owner, credential, 1, HttpMethod.Post, "/api/v2/releases", new { version = Version(), projectId = _world.ProjectId, channelId = _world.ChannelId });
        var id = created.Data!["id"]!.GetValue<int>();

        var location = await _api.SendAsync(_owner, credential, 1, HttpMethod.Get, created.Header("Location"));
        var legacy = await _api.GetAsync(_owner, $"/api/releases/{id}");

        created.Status.ShouldBe(HttpStatusCode.Created);
        created.Code.ShouldBe(201);
        created.Header("Location").ShouldBe($"/api/v2/releases/{id}");
        location.Status.ShouldBe(HttpStatusCode.OK);
        location.Raw.ShouldBe(legacy.Raw);
    }

    [Fact]
    public async Task DeploymentSummary_IsOptInOnV2Only()
    {
        var id = await CreateAsync();
        var legacy = await _api.GetAsync(_owner, $"/api/releases/{id}");
        var legacyWithQuery = await _api.GetAsync(_owner, $"/api/releases/{id}?includeDeploymentSummary=true");
        var detail = await _api.GetAsync(_owner, $"/api/v2/releases/{id}");
        var preview = await _api.GetAsync(_owner, $"/api/v2/releases/{id}?includeDeploymentSummary=true");

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacyWithQuery.Raw.ShouldBe(legacy.Raw);
        detail.Raw.ShouldBe(legacy.Raw);
        detail.Data!.AsObject().ContainsKey("deploymentCount").ShouldBeFalse();
        preview.Data!["deploymentCount"]!.GetValue<int>().ShouldBe(0);
        preview.Data["canDelete"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Theory]
    [InlineData("GET", "{0}/variable-snapshot", "/api/releases/{0}/variable-snapshot")]
    [InlineData("GET", "{0}/progression", "/api/releases/{0}/progression")]
    public async Task SubResources_CarryTheLegacyBody(string method, string canonicalSuffix, string legacyPath)
    {
        var id = await CreateAsync();

        var canonical = await _api.SendAsync(_owner, Credential.Jwt, 1, new HttpMethod(method), "/api/v2/releases/" + string.Format(canonicalSuffix, id));
        var legacy = await _api.GetAsync(_owner, string.Format(legacyPath, id));

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData("GET", "/api/v2/releases/987654")]
    [InlineData("GET", "/api/v2/releases/987654/variable-snapshot")]
    [InlineData("GET", "/api/v2/releases/987654/progression")]
    [InlineData("PUT", "/api/v2/releases/987654")]
    [InlineData("PUT", "/api/v2/releases/987654/variable-snapshot")]
    [InlineData("DELETE", "/api/v2/releases/987654")]
    public async Task MissingRelease_Answers404(string method, string path)
    {
        var body = method == "PUT" && !path.EndsWith("snapshot") ? new { release = new { version = "x" } } : null;

        var response = await _api.SendAsync(_owner, Credential.Jwt, 1, new HttpMethod(method), path, body);

        response.Status.ShouldBe(HttpStatusCode.NotFound);
        response.Code.ShouldBe(404);
        response.Body!["msg"]!.GetValue<string>().ShouldBe("Release 987654 not found");
    }

    [Fact]
    public async Task Update_TheRouteIdWins_OverTheBodyId()
    {
        var target = await CreateAsync();
        var bystander = await CreateAsync();

        var response = await _api.SendAsync(_owner, Credential.Jwt, 1, HttpMethod.Put, $"/api/v2/releases/{target}", new { id = bystander, release = new { version = "renamed", releaseNote = "note" } });
        var bystanderAfter = await _api.GetAsync(_owner, $"/api/v2/releases/{bystander}");

        response.Status.ShouldBe(HttpStatusCode.OK);
        response.Data!["id"]!.GetValue<int>().ShouldBe(target);
        response.Data!["version"]!.GetValue<string>().ShouldBe("renamed");
        bystanderAfter.Data!["version"]!.GetValue<string>().ShouldNotBe("renamed");
    }

    [Fact]
    public async Task VariableSnapshotRefresh_TakesANewSnapshot()
    {
        var id = await CreateAsync();

        var refreshed = await _api.SendAsync(_owner, Credential.Jwt, 1, HttpMethod.Put, $"/api/v2/releases/{id}/variable-snapshot");
        var snapshot = await _api.GetAsync(_owner, $"/api/v2/releases/{id}/variable-snapshot");

        refreshed.Status.ShouldBe(HttpStatusCode.OK);
        refreshed.Code.ShouldBe(200);
        snapshot.Data!["variableSnapshot"]!["id"]!.GetValue<int>().ShouldBeGreaterThan(0);
    }

    [Theory]
    [InlineData("Project Viewer", "/api/v2/releases/{0}/variable-snapshot")]
    [InlineData("Project Viewer", "/api/releases/{0}/variable-snapshot")]
    [InlineData("Project Deployer", "/api/v2/releases/{0}/variable-snapshot")]
    [InlineData("Release Reader", "/api/v2/releases/{0}/variable-snapshot")]
    [InlineData("Release Reader", "/api/releases/{0}/variable-snapshot")]
    [InlineData("Space Owner", "/api/v2/releases/{0}/variable-snapshot")]
    public async Task VariableSnapshot_ShowsEveryReaderTheMask_NeverTheSensitiveValue(string roleName, string path)
    {
        const string secret = "s3cret-of-the-release";

        await AddVariablesAsync(("Password", secret, true), ("LogLevel", "info", false));

        var id = await CreateAsync();
        var reader = await DeliverySeed.CreateCallerAsync(_fixture, ReaderRole(roleName), 1);

        foreach (var credential in new[] { Credential.Jwt, Credential.ApiKey })
        {
            var response = await _api.SendAsync(reader, credential, 1, HttpMethod.Get, string.Format(path, id));
            var variables = response.Data!["variableSnapshot"]!["data"]!["variables"]!.AsArray();

            response.Status.ShouldBe(HttpStatusCode.OK);
            response.Raw.ShouldNotContain(secret, Case.Sensitive, $"{roleName} read a sensitive value from {path} by {credential}");
            variables.Single(v => v!["name"]!.GetValue<string>() == "Password")!["value"]!.GetValue<string>().ShouldBe(MaskedSensitiveValues.Mask);
            variables.Single(v => v!["name"]!.GetValue<string>() == "LogLevel")!["value"]!.GetValue<string>().ShouldBe("info");
        }
    }

    [Fact]
    public async Task Delete_RemovesTheRelease_AndAnswers200()
    {
        var id = await CreateAsync();

        var deleted = await _api.SendAsync(_owner, Credential.Jwt, 1, HttpMethod.Delete, $"/api/v2/releases/{id}?id=1");
        var after = await _api.GetAsync(_owner, $"/api/v2/releases/{id}");

        deleted.Status.ShouldBe(HttpStatusCode.OK);
        deleted.Code.ShouldBe(200);
        after.Status.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Delete_RemovesTheSelectedPackages_AndRecordsDocumentDeleted()
    {
        var id = await CreateAsync();
        await InsertSelectedPackageAsync(id);

        var deleted = await _api.SendAsync(_owner, Credential.Jwt, 1, HttpMethod.Delete, $"/api/v2/releases/{id}");

        deleted.Status.ShouldBe(HttpStatusCode.OK);
        (await SelectedPackageCountAsync(id)).ShouldBe(0);
        (await DocumentDeletedEventsAsync(id)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Delete_ExplicitConfirmation_ProtectsCurrentAndDeletesSupersededHistory()
    {
        var id = await CreateAsync();
        await CompleteSuccessfulDeploymentAsync(id);
        var detail = await _api.GetAsync(_owner, $"/api/v2/releases/{id}?includeDeploymentSummary=true");
        detail.Data!["deploymentCount"]!.GetValue<int>().ShouldBe(1);
        detail.Data!["deploymentEnvironments"]!.AsArray().Count.ShouldBe(1);
        detail.Data["canDelete"]!.GetValue<bool>().ShouldBeFalse();
        detail.Data["deletionBlockedReason"]!.GetValue<string>().ShouldContain("still in use");

        var version = detail.Data["deploymentVersion"]!.GetValue<string>();
        var path = $"/api/v2/releases/{id}?deleteDeployments=true&expectedDeploymentCount=1&expectedDeploymentVersion={version}";
        var conflict = await _api.SendAsync(_owner, Credential.Jwt, 1, HttpMethod.Delete, path);
        conflict.Status.ShouldBe(HttpStatusCode.Conflict);
        conflict.Body!["msg"]!.GetValue<string>().ShouldContain("still in use");

        var next = await CreateAsync();
        await CompleteSuccessfulDeploymentAsync(next);
        var refreshed = await _api.GetAsync(_owner, $"/api/v2/releases/{id}?includeDeploymentSummary=true");
        refreshed.Data!["canDelete"]!.GetValue<bool>().ShouldBeTrue();
        refreshed.Data["deploymentVersion"]!.GetValue<string>().ShouldBe(version);
        var deleted = await _api.SendAsync(_owner, Credential.Jwt, 1, HttpMethod.Delete, path);
        deleted.Status.ShouldBe(HttpStatusCode.OK);
        (await _api.GetAsync(_owner, $"/api/v2/releases/{id}")).Status.ShouldBe(HttpStatusCode.NotFound);
        var audit = (await DocumentDeletedEventsAsync(id)).ShouldHaveSingleItem();
        audit.UserId.ShouldNotBeNull();
        audit.Username.ShouldNotBe("system");
        audit.ReferencesJson.ShouldContain("DeploymentIds");
        (await _api.GetAsync(_owner, $"/api/v2/releases/{next}")).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ReleaseDeletionAudit_BothFeeds_HideImpactOutsideDeploymentScope()
    {
        var id = await CreateAsync();
        await CompleteSuccessfulDeploymentAsync(id);
        await CompleteSuccessfulDeploymentAsync(await CreateAsync());
        var summary = await _api.GetAsync(_owner, $"/api/v2/releases/{id}?includeDeploymentSummary=true");
        var version = summary.Data!["deploymentVersion"]!.GetValue<string>();
        var path = $"/api/v2/releases/{id}?deleteDeployments=true&expectedDeploymentCount=1&expectedDeploymentVersion={version}";
        (await _api.SendAsync(_owner, Credential.ApiKey, 1, HttpMethod.Delete, path)).Status.ShouldBe(HttpStatusCode.OK);
        var audit = (await DocumentDeletedEventsAsync(id)).ShouldHaveSingleItem();
        var other = await DeliverySeed.CreateAsync(_fixture, $"audit-{Guid.NewGuid():N}");
        var scoped = await InfrastructureTestUsers.CreateAsync(_fixture, BuiltInRoles.ProjectViewer, 1, other.EnvironmentId);
        var projectOnly = await DeliverySeed.CreateCallerAsync(_fixture, new BuiltInRoleDefinition
        {
            Name = "Audit without deployments", Permissions = [Permission.ProjectView]
        }, 1);

        foreach (var (route, key) in new[] { ("/api/v2/events", "items"), ("/api/events/list", "events") })
        foreach (var caller in new[] { _owner, projectOnly, new DeliveryCaller(scoped.Jwt, scoped.ApiKey) })
        {
            var page = await _api.GetAsync(caller, $"{route}?projectId={_world.ProjectId}&documentType=Release&documentId={id}");
            page.Status.ShouldBe(HttpStatusCode.OK);
            var entry = page.Data![key]!.AsArray().Single(e => e!["id"]!.GetValue<long>() == audit.Id);
            var json = entry!["referencesJson"]!.GetValue<string>();
            json.ShouldContain("Release");
            foreach (var field in new[] { "DeploymentCount", "EnvironmentIds", "DeploymentIds" })
                json.Contains(field).ShouldBe(caller == _owner);
        }
        (await DocumentDeletedEventsAsync(id)).Single().ReferencesJson.ShouldBe(audit.ReferencesJson);
    }

    [Fact]
    public async Task ReleaseDeletionAudit_BothFeeds_ReadLegacyReferencesWithoutDocumentType()
    {
        var id = await CreateAsync();
        var legacy = new Event { Category = EventCategory.DocumentDeleted, SpaceId = 1, ProjectId = _world.ProjectId, ReleaseId = id, ReferencesJson = "{}" };
        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, work) =>
        {
            await repository.InsertAsync(legacy);
            await work.SaveChangesAsync();
        });
        foreach (var (route, key) in new[] { ("/api/v2/events", "items"), ("/api/events/list", "events") })
        {
            var page = await _api.GetAsync(_owner, $"{route}?projectId={_world.ProjectId}&releaseId={id}");
            page.Status.ShouldBe(HttpStatusCode.OK);
            var entry = page.Data![key]!.AsArray().Single(e => e!["id"]!.GetValue<long>() == legacy.Id);
            entry!["referencesJson"]!.GetValue<string>().ShouldBe("{}");
        }
    }

    [Fact]
    public async Task Summary_ReleaseOnlyUser_CanStillDeleteUndeployedRelease()
    {
        var caller = await DeliverySeed.CreateCallerAsync(_fixture, new BuiltInRoleDefinition
        {
            Name = "Release only delete", Permissions = [Permission.ReleaseView, Permission.ReleaseDelete]
        }, 1);
        var id = await CreateAsync();
        var summary = await _api.GetAsync(caller, $"/api/v2/releases/{id}?includeDeploymentSummary=true");
        summary.Data!["deploymentCount"]!.GetValue<int>().ShouldBe(0);
        summary.Data["canDelete"]!.GetValue<bool>().ShouldBeTrue();
        (await _api.SendAsync(caller, Credential.Jwt, 1, HttpMethod.Delete, $"/api/v2/releases/{id}")).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Cascade_RequiresFullPermissionsAndConfirmation_OnBothRoutes()
    {
        var id = await CreateAsync();
        await CompleteSuccessfulDeploymentAsync(id);
        await CompleteSuccessfulDeploymentAsync(await CreateAsync());
        var detail = await _api.GetAsync(_owner, $"/api/v2/releases/{id}?includeDeploymentSummary=true");
        var version = detail.Data!["deploymentVersion"]!.GetValue<string>();
        var path = $"/api/v2/releases/{id}?deleteDeployments=true";
        var confirmed = $"{path}&expectedDeploymentCount=1&expectedDeploymentVersion={version}";
        var body = new { releaseId = id, deleteDeployments = true, expectedDeploymentCount = 1, expectedDeploymentVersion = version };
        var releaseOnly = await DeliverySeed.CreateCallerAsync(_fixture, new BuiltInRoleDefinition
        {
            Name = "Release only delete", Permissions = [Permission.ReleaseView, Permission.ReleaseDelete]
        }, 1);
        var role = new BuiltInRoleDefinition
        {
            Name = "Scoped release and deployment", Permissions = [Permission.ReleaseView, Permission.ReleaseDelete, Permission.DeploymentView, Permission.DeploymentDelete]
        };
        var other = await DeliverySeed.CreateAsync(_fixture, $"other-{Guid.NewGuid():N}");
        var scoped = await InfrastructureTestUsers.CreateAsync(_fixture, role, 1, other.EnvironmentId);
        var wrongProject = await DeliverySeed.CreateCallerAsync(_fixture, role, 1, other.ProjectId);

        foreach (var caller in new[] { releaseOnly, new DeliveryCaller(scoped.Jwt, scoped.ApiKey) })
        {
            var hidden = await _api.GetAsync(caller, $"/api/v2/releases/{id}?includeDeploymentSummary=true");
            hidden.Status.ShouldBe(HttpStatusCode.OK);
            hidden.Data!["canDelete"]!.GetValue<bool>().ShouldBeFalse();
            hidden.Data!["deploymentCount"].ShouldBeNull();
            hidden.Data["deploymentVersion"].ShouldBeNull();
            hidden.Data["deploymentEnvironments"]!.AsArray().ShouldBeEmpty();
            hidden.Data["hasHiddenEnvironments"]!.GetValue<bool>().ShouldBeTrue();
            (await _api.SendAsync(caller, Credential.ApiKey, 1, HttpMethod.Delete, confirmed)).Status.ShouldBe(HttpStatusCode.Forbidden);
            var legacy = await _api.PostAsync(caller, "/api/releases/delete", body);
            legacy.Status.ShouldBe(HttpStatusCode.OK);
            legacy.Code.ShouldBe(403);
        }

        var viewer = await DeliverySeed.CreateCallerAsync(_fixture, new BuiltInRoleDefinition
        {
            Name = "View but cannot delete deployments", Permissions = [Permission.ReleaseView, Permission.ReleaseDelete, Permission.DeploymentView]
        }, 1);
        var visible = await _api.GetAsync(viewer, $"/api/v2/releases/{id}?includeDeploymentSummary=true");
        visible.Data!["deploymentCount"]!.GetValue<int>().ShouldBe(1);
        visible.Data["canDelete"]!.GetValue<bool>().ShouldBeFalse();
        visible.Data["deploymentVersion"].ShouldBeNull();
        (await _api.SendAsync(viewer, Credential.Jwt, 1, HttpMethod.Delete, confirmed)).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await _api.PostAsync(viewer, "/api/releases/delete", body)).Code.ShouldBe(403);
        (await _api.SendAsync(wrongProject, Credential.Jwt, 1, HttpMethod.Delete, confirmed)).Status.ShouldBe(HttpStatusCode.Forbidden);
        var otherSpace = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var otherOwner = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, otherSpace);
        (await _api.SendAsync(otherOwner, Credential.Jwt, otherSpace, HttpMethod.Delete, confirmed)).Status.ShouldBeOneOf(HttpStatusCode.NotFound, HttpStatusCode.Forbidden);
        foreach (var suffix in new[] { "", "&expectedDeploymentCount=1", $"&expectedDeploymentVersion={version}", $"&expectedDeploymentCount=-1&expectedDeploymentVersion={version}" })
            (await _api.SendAsync(_owner, Credential.Jwt, 1, HttpMethod.Delete, path + suffix)).Status.ShouldBe(HttpStatusCode.Conflict);

        (await DocumentDeletedEventsAsync(id)).ShouldBeEmpty();
        (await _api.GetAsync(_owner, $"/api/v2/releases/{id}?includeDeploymentSummary=true")).Data!["deploymentCount"]!.GetValue<int>().ShouldBe(1);
        (await _api.SendAsync(_owner, Credential.ApiKey, 1, HttpMethod.Post, "/api/releases/delete", body)).Status.ShouldBe(HttpStatusCode.OK);
        (await DocumentDeletedEventsAsync(id)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Delete_OfADeployedRelease_Answers409_AndKeepsTheReleaseAndItsSelectedPackages()
    {
        var id = await CreateAsync();
        await InsertSelectedPackageAsync(id);
        await CompleteSuccessfulDeploymentAsync(id);

        var deleted = await _api.SendAsync(_owner, Credential.Jwt, 1, HttpMethod.Delete, $"/api/v2/releases/{id}");
        var after = await _api.GetAsync(_owner, $"/api/v2/releases/{id}");

        deleted.Status.ShouldBe(HttpStatusCode.Conflict);
        deleted.Code.ShouldBe(409);
        deleted.Body!["msg"]!.GetValue<string>().ShouldContain("cannot be deleted manually");
        after.Status.ShouldBe(HttpStatusCode.OK);
        (await SelectedPackageCountAsync(id)).ShouldBe(1);
        (await DocumentDeletedEventsAsync(id)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("POST", "/api/v2/releases", "ReleaseCreate")]
    [InlineData("DELETE", "/api/v2/releases/{0}", "ReleaseDelete")]
    [InlineData("PUT", "/api/v2/releases/{0}/variable-snapshot", "ReleaseEdit")]
    public async Task PermissionDenied_Answers403(string method, string path, string permission)
    {
        var id = await CreateAsync();
        var body = method == "POST" ? new { version = Version(), projectId = _world.ProjectId, channelId = _world.ChannelId } : null;

        var response = await _api.SendAsync(_viewer, Credential.ApiKey, 1, new HttpMethod(method), string.Format(path, id), body);

        response.Status.ShouldBe(HttpStatusCode.Forbidden);
        response.Body!["missingPermission"]!.GetValue<string>().ShouldBe(permission);
    }

    [Fact]
    public async Task List_PagesTheReleasesTheLegacyListShows()
    {
        await CreateAsync();
        await CreateAsync();
        await CreateAsync();

        var legacy = await _api.GetAsync(_owner, $"/api/releases/list?projectId={_world.ProjectId}&pageIndex=1&pageSize=50");
        var canonical = await _api.GetAsync(_owner, $"/api/v2/releases?projectId={_world.ProjectId}&take={PagedRequest.MaxTake}");
        var page = await _api.GetAsync(_owner, $"/api/v2/releases?projectId={_world.ProjectId}&skip=1&take=1");

        WithoutDeployedMarker(canonical.Data!["items"]!).ShouldBe(legacy.Data!["releases"]!.ToJsonString());
        canonical.Data!["totalCount"]!.GetValue<int>().ShouldBe(3);
        page.Data!["items"]!.AsArray().Single()!["id"]!.GetValue<int>().ShouldBe(legacy.Data!["releases"]![1]!["id"]!.GetValue<int>());
    }

    [Fact]
    public async Task List_MarksTheReleasesTheLegacyListReportsAsCurrentlyDeployed()
    {
        var deployed = await CreateAsync();
        var notDeployed = await CreateAsync();

        await CompleteSuccessfulDeploymentAsync(notDeployed);
        await CompleteSuccessfulDeploymentAsync(deployed);

        var legacy = await _api.GetAsync(_owner, $"/api/releases/list?projectId={_world.ProjectId}");
        var canonical = await _api.GetAsync(_owner, $"/api/v2/releases?projectId={_world.ProjectId}");
        var marked = canonical.Data!["items"]!.AsArray().Where(n => n!["isCurrentlyDeployed"]!.GetValue<bool>()).Select(n => n!["id"]!.GetValue<int>()).ToList();

        legacy.Data!["currentDeployedReleaseIds"]!.AsArray().Select(n => n!.GetValue<int>()).ShouldBe([deployed]);
        marked.ShouldBe([deployed]);
        marked.ShouldNotContain(notDeployed);
    }

    [Theory]
    [InlineData("take=0")]
    [InlineData("take=501")]
    [InlineData("skip=-1")]
    public async Task List_InvalidPaging_Answers400(string query)
    {
        var response = await _api.GetAsync(_owner, $"/api/v2/releases?projectId={_world.ProjectId}&{query}");

        response.Status.ShouldBe(HttpStatusCode.BadRequest);
        response.Body!["fieldErrors"]!.AsArray().ShouldNotBeEmpty();
    }

    [Fact]
    public async Task List_ShowsOnlyTheRequestSpace()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var caller = new DeliveryCaller(await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, 1, spaceB), null);
        var inA = await InsertReleaseAsync(1);
        var inB = await InsertReleaseAsync(spaceB);

        var listedInA = await ListIdsAsync(caller, 1);
        var listedInB = await ListIdsAsync(caller, spaceB);

        listedInA.ShouldContain(inA);
        listedInA.ShouldNotContain(inB);
        listedInB.ShouldBe([inB]);
    }

    [Fact]
    public async Task List_IsRefusedToACallerScopedToOtherProjects_AndServedForItsOwn()
    {
        var other = await DeliverySeed.CreateAsync(_fixture, $"rel-other-{Guid.NewGuid():N}");
        var scoped = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, 1, other.ProjectId);

        var outOfScope = await _api.GetAsync(scoped, $"/api/v2/releases?projectId={_world.ProjectId}");
        var inScope = await _api.GetAsync(scoped, $"/api/v2/releases?projectId={other.ProjectId}");

        outOfScope.Status.ShouldBe(HttpStatusCode.Forbidden, "naming a project outside the caller's scope is refused, as on the legacy list");
        inScope.Status.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("GET", "/api/releases/{0}", true, "/api/v2/releases")]
    [InlineData("GET", "/api/releases/list?projectId={1}", true, "/api/v2/releases")]
    [InlineData("POST", "/api/releases/update-variables", true, "/api/v2/releases")]
    [InlineData("GET", "/api/v2/releases/{0}", false, null)]
    [InlineData("GET", "/api/v2/releases?projectId={1}", false, null)]
    public async Task OnlyLegacyRoutes_AdvertiseDeprecationAndTheirSuccessor(string method, string path, bool legacy, string successor)
    {
        var id = await CreateAsync();
        var body = method == "POST" ? new { releaseId = id } : null;

        var response = await _api.SendAsync(_owner, Credential.Jwt, 1, new HttpMethod(method), string.Format(path, id, _world.ProjectId), body);

        response.Header("Deprecation").ShouldBe(legacy ? DeprecationSince20261201 : null);
        response.Header("Link").ShouldBe(legacy ? $"<{successor}>; rel=\"successor-version\"" : null);
    }

    private static string Version() => $"1.0.{Guid.NewGuid().GetHashCode() & 0x7fffffff}";

    private static BuiltInRoleDefinition ReaderRole(string name) => name switch
    {
        "Project Viewer" => BuiltInRoles.ProjectViewer,
        "Project Deployer" => BuiltInRoles.ProjectDeployer,
        "Space Owner" => BuiltInRoles.SpaceOwner,
        _ => new BuiltInRoleDefinition { Name = name, Permissions = [Permission.ReleaseView] }
    };

    private Task AddVariablesAsync(params (string Name, string Value, bool IsSensitive)[] variables) => _fixture.Run<IRepository, IVariableDataProvider>(async (repository, provider) =>
    {
        var project = await repository.GetByIdAsync<Project>(_world.ProjectId).ConfigureAwait(false);
        var rows = variables.Select(v => new Variable { VariableSetId = project.VariableSetId, Name = v.Name, Value = v.Value, Description = string.Empty, Type = VariableType.String, IsSensitive = v.IsSensitive, LastModifiedDate = DateTimeOffset.UtcNow }).ToList();

        await provider.AddVariablesAsync(project.VariableSetId, rows).ConfigureAwait(false);
    });

    private async Task<int> CreateAsync()
    {
        var created = await _api.PostAsync(_owner, "/api/v2/releases", new { version = Version(), projectId = _world.ProjectId, channelId = _world.ChannelId });

        return created.Data!["id"]!.GetValue<int>();
    }

    // Stored directly: the release was created with no packages, and the point is what the delete does with the rows it selects.
    private Task InsertSelectedPackageAsync(int releaseId) => _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        await repository.InsertAsync(new ReleaseSelectedPackage { ReleaseId = releaseId, FeedId = 1, ActionName = "Deploy", Version = "1.0.0" }).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
    });

    private Task<int> SelectedPackageCountAsync(int releaseId) => _fixture.Run<IRepository, int>(repository => repository.QueryNoTracking<ReleaseSelectedPackage>(p => p.ReleaseId == releaseId).CountAsync());

    private Task<List<Event>> DocumentDeletedEventsAsync(int releaseId) => _fixture.Run<IRepository, List<Event>>(repository => repository.QueryNoTracking<Event>(e => e.Category == EventCategory.DocumentDeleted && e.ReleaseId == releaseId).ToListAsync());

    private static string WithoutDeployedMarker(System.Text.Json.Nodes.JsonNode items)
    {
        var clone = items.DeepClone().AsArray();

        foreach (var item in clone) item!.AsObject().Remove("isCurrentlyDeployed");

        return clone.ToJsonString();
    }

    private async Task CompleteSuccessfulDeploymentAsync(int releaseId)
    {
        var deployment = await _api.PostAsync(_owner, "/api/v2/deployments", new { releaseId, environmentId = _world.EnvironmentId });
        var completion = new DeploymentCompletion { DeploymentId = deployment.Data!["deployment"]!["id"]!.GetValue<int>(), State = "Success", CompletedTime = DateTimeOffset.UtcNow, SpaceId = 1 };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var row = await repository.GetByIdAsync<Deployment>(completion.DeploymentId);
            await repository.ExecuteUpdateAsync<ServerTask>(t => t.Id == row.TaskId, update => update.SetProperty(t => t.State, "Success"), CancellationToken.None);
            await repository.InsertAsync(completion).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
        });
    }

    private async Task<List<int>> ListIdsAsync(DeliveryCaller caller, int spaceId)
    {
        var response = await _api.GetAsync(caller, $"/api/v2/releases?projectId={_world.ProjectId}&take={PagedRequest.MaxTake}", spaceId);

        return response.Data!["items"]!.AsArray().Select(n => n!["id"]!.GetValue<int>()).ToList();
    }

    private async Task<int> InsertReleaseAsync(int spaceId)
    {
        var release = new ReleaseEntity { Version = Version(), ProjectId = _world.ProjectId, ChannelId = _world.ChannelId, SpaceId = spaceId, LastModifiedDate = DateTimeOffset.UtcNow };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(release).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
        });

        return release.Id;
    }
}
