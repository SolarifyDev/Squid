using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Teams;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Enums.Account;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: <c>api/v2/projects/{id}/access/roles</c> over HTTP through the production API host on a TestServer over a real, isolated Postgres database: a person without any role is given
/// one on a project by its owner, signs in with it and loses it again.
/// </summary>
[Trait("Category", "E2E")]
public class ProjectRolesE2ETests(ApiHostE2EFixture<ProjectRolesE2ETests> fixture) : IClassFixture<ApiHostE2EFixture<ProjectRolesE2ETests>>, IAsyncLifetime
{
    private readonly DeliveryApi _api = new(fixture.Client);

    private DeliveryWorld _world;
    private DeliveryCaller _projectOwner;
    private DeliveryCaller _viewer;
    private DeliveryCaller _person;
    private string _personName;
    private int _personId;

    private string Roles => $"/api/v2/projects/{_world.ProjectId}/access/roles";

    public async Task InitializeAsync()
    {
        _world = await DeliverySeed.CreateAsync(fixture, $"roles-{Guid.NewGuid():N}"[..20]);
        _projectOwner = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.ProjectOwner, 1, _world.ProjectId);
        _viewer = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.ProjectViewer, 1);

        _personName = $"person-{Guid.NewGuid():N}"[..20];
        _person = new DeliveryCaller((await IdentityTestUsers.CreatePersonAsync(fixture, _personName)).Jwt, null);
        _personId = await IdentityTestUsers.UserIdAsync(fixture, _personName);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task AProjectOwner_LetsAPersonIn_ChangesWhatTheyMay_AndTakesItAway(Credential credential)
    {
        (await SeesProjectAsync()).ShouldBeFalse();

        var given = await SendAsync(_projectOwner, credential, HttpMethod.Post, Roles, new { userIds = new[] { _personId }, userRoleId = await RoleAsync(BuiltInRoles.ProjectViewer.Name), allEnvironments = true });

        given.Status.ShouldBe(HttpStatusCode.OK, given.Raw);
        var role = given.Data!["roles"]!.AsArray().Single()!;
        var path = $"{Roles}/{role["id"]}";
        (role["userId"]!.GetValue<int>(), role["userRoleName"]!.GetValue<string>(), role["allEnvironments"]!.GetValue<bool>()).ShouldBe((_personId, "Project Viewer", true));
        (await SeesProjectAsync()).ShouldBeTrue();

        var changed = await SendAsync(_projectOwner, credential, HttpMethod.Put, path, new { projectId = 987654, projectRoleId = 987654, userRoleId = await RoleAsync(BuiltInRoles.ProjectOwner.Name), environmentIds = new[] { _world.EnvironmentId } });

        changed.Status.ShouldBe(HttpStatusCode.OK, changed.Raw);
        (changed.Data!["userRoleName"]!.GetValue<string>(), changed.Data["allEnvironments"]!.GetValue<bool>(), changed.Data["environmentIds"]!.AsArray().Single()!.GetValue<int>()).ShouldBe(("Project Owner", false, _world.EnvironmentId));

        var list = await _api.GetAsync(_projectOwner, $"{Roles}?skip=1&take=1");
        list.Data!["totalCount"]!.GetValue<int>().ShouldBe(2, "the owner's team and the person");
        list.Data["items"]!.AsArray().Single()!["userId"]!.GetValue<int>().ShouldBe(_personId);

        (await SendAsync(_projectOwner, credential, HttpMethod.Delete, path)).Status.ShouldBe(HttpStatusCode.OK);

        (await SeesProjectAsync()).ShouldBeFalse();
        (await SendAsync(_projectOwner, credential, HttpMethod.Delete, path)).Status.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task EachCaller_ReadsWhatTheyMayDoWithTheProject()
    {
        var mine = $"/api/v2/projects/{_world.ProjectId}/my-permissions";
        (await SendAsync(_projectOwner, Credential.Jwt, HttpMethod.Post, Roles, new { userIds = new[] { _personId }, userRoleId = await RoleAsync(BuiltInRoles.ProjectOwner.Name), environmentIds = new[] { _world.EnvironmentId } })).Status.ShouldBe(HttpStatusCode.OK);

        var answer = await _api.GetAsync(_person, mine);
        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        var permissions = answer.Data!["permissions"]!.AsArray();
        permissions.Select(p => p!["permission"]!.GetValue<string>()).ShouldBe(BuiltInRoles.ProjectOwner.Permissions.Select(p => p.ToString()), ignoreOrder: true);
        permissions.ShouldAllBe(p => !p!["allEnvironments"]!.GetValue<bool>() && p["environmentIds"]!.AsArray().Single()!.GetValue<int>() == _world.EnvironmentId);

        (await _api.GetAsync(_projectOwner, mine)).Data!["permissions"]!.AsArray().ShouldAllBe(p => p!["allEnvironments"]!.GetValue<bool>());
    }

    // They hold no right to read the list of all roles.
    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task AProjectOwner_ReadsTheRolesTheyMayGive_AndAViewerDoesNot(Credential credential)
    {
        var available = $"/api/v2/projects/{_world.ProjectId}/access/available-roles";

        var answer = await SendAsync(_projectOwner, credential, HttpMethod.Get, available);

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        var roles = answer.Data!["roles"]!.AsArray();
        roles.Select(role => role!["name"]!.GetValue<string>()).ShouldContain(BuiltInRoles.ProjectOwner.Name);
        roles.Select(role => role!["name"]!.GetValue<string>()).ShouldNotContain(BuiltInRoles.SpaceOwner.Name);
        roles.ShouldAllBe(role => role!["allEnvironments"]!.GetValue<bool>());
        (await SendAsync(_viewer, credential, HttpMethod.Get, available)).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(_projectOwner, credential, HttpMethod.Get, "/api/v2/user-roles")).Status.ShouldBe(HttpStatusCode.Forbidden);
    }

    // A deployment itself is read only by whoever has a role for it.
    [Fact]
    public async Task AMemberWithARoleForOneEnvironment_ReadsThatTheOthersAreOpenToThemOnlyAsAMember()
    {
        var elsewhere = await DeliverySeed.CreateAsync(fixture, $"other-{Guid.NewGuid():N}"[..20]);
        await fixture.Run<ITeamDataProvider>(async teams =>
        {
            var team = new Team { Name = $"members-{_personId}", SpaceId = 1 };
            await teams.AddAsync(team);
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = _personId });
        });
        (await SendAsync(_projectOwner, Credential.Jwt, HttpMethod.Post, Roles, new { userIds = new[] { _personId }, userRoleId = await RoleAsync(BuiltInRoles.ProjectViewer.Name), environmentIds = new[] { elsewhere.EnvironmentId } })).Status.ShouldBe(HttpStatusCode.OK);
        (await SendAsync(_projectOwner, Credential.Jwt, HttpMethod.Put, $"/api/v2/projects/{_world.ProjectId}/access", new { access = "Open" })).Status.ShouldBe(HttpStatusCode.OK);
        var release = await _api.PostAsync(_projectOwner, "/api/v2/releases", new { version = "1.0.0", projectId = _world.ProjectId, channelId = _world.ChannelId });
        var deployed = await _api.PostAsync(_projectOwner, "/api/v2/deployments", new { releaseId = release.Data!["id"]!.GetValue<int>(), environmentId = _world.EnvironmentId });
        deployed.Status.ShouldBe(HttpStatusCode.Created, deployed.Raw);

        var mine = (await _api.GetAsync(_person, $"/api/v2/projects/{_world.ProjectId}/my-permissions")).Data!;

        var viewed = mine["permissions"]!.AsArray().Single(p => p!["permission"]!.GetValue<string>() == "DeploymentView")!;
        (viewed["allEnvironments"]!.GetValue<bool>(), viewed["environmentIds"]!.AsArray().Single()!.GetValue<int>()).ShouldBe((false, elsewhere.EnvironmentId));
        mine["asMember"]!.AsArray().Select(p => p!.GetValue<string>()).ShouldContain("DeploymentView");
        (await _api.GetAsync(_person, deployed.Header("Location"))).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await _api.GetAsync(_projectOwner, deployed.Header("Location"))).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task WhatIsRefused_SaysWhy()
    {
        var viewer = await RoleAsync(BuiltInRoles.ProjectViewer.Name);
        var owners = (await _api.GetAsync(_projectOwner, Roles)).Data!["items"]!.AsArray().Single()!;

        (await GiveAsync(_viewer, viewer)).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await _api.GetAsync(_viewer, Roles)).Status.ShouldBe(HttpStatusCode.Forbidden);

        var spaceOwner = await GiveAsync(_projectOwner, await RoleAsync(BuiltInRoles.SpaceOwner.Name));
        (spaceOwner.Status, spaceOwner.Body!["msg"]!.GetValue<string>()).ShouldBe((HttpStatusCode.BadRequest, "The role Space Owner is not one for a single project. Choose another role."));

        var last = await SendAsync(_projectOwner, Credential.Jwt, HttpMethod.Delete, $"{Roles}/{owners["id"]}");
        (last.Status, last.Body!["msg"]!.GetValue<string>()).ShouldBe((HttpStatusCode.Conflict, "This is the last owner of the project. Give somebody else the owner role in every environment first."));

        (await GiveAsync(_projectOwner, viewer)).Status.ShouldBe(HttpStatusCode.OK);
        (await GiveAsync(_projectOwner, viewer)).Status.ShouldBe(HttpStatusCode.Conflict);
        (await SendAsync(_projectOwner, Credential.Jwt, HttpMethod.Post, Roles, new { userIds = new[] { _personId }, userRoleId = viewer })).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await SendAsync(_projectOwner, Credential.Jwt, HttpMethod.Post, Roles, new { userRoleId = viewer, allEnvironments = true })).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await SendAsync(_projectOwner, Credential.Jwt, HttpMethod.Post, Roles, new { userIds = new[] { 987654 }, userRoleId = viewer, allEnvironments = true })).Status.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AnOwner_ReadsWhoSeesTheProjectAndWhy_AndWhatAnotherSettingWouldChange()
    {
        var access = $"/api/v2/projects/{_world.ProjectId}/access";
        var given = await GiveAsync(_projectOwner, await RoleAsync(BuiltInRoles.ProjectViewer.Name));

        var people = await _api.GetAsync(_projectOwner, $"{access}/people?take=500");
        people.Status.ShouldBe(HttpStatusCode.OK, people.Raw);
        var everybody = people.Data!["items"]!.AsArray();
        people.Data["totalCount"]!.GetValue<int>().ShouldBe(everybody.Count);
        var role = everybody.Single(p => p!["userId"]!.GetValue<int>() == _personId)!["roles"]!.AsArray().Single()!;
        (role["id"]!.GetValue<int>(), role["userRoleName"]!.GetValue<string>(), role["namesTheProject"]!.GetValue<bool>(), role["allEnvironments"]!.GetValue<bool>()).ShouldBe((given.Data!["roles"]!.AsArray().Single()!["id"]!.GetValue<int>(), "Project Viewer", true, true));
        role["permissions"]!.AsArray().Select(p => p!.GetValue<string>()).ShouldContain("ProjectView");

        var losing = await _api.GetAsync(_projectOwner, $"{access}/changes?access=private&take=500");
        losing.Status.ShouldBe(HttpStatusCode.OK, losing.Raw);
        var losers = losing.Data!["items"]!.AsArray();
        losers.ShouldNotBeEmpty("the viewer of the space");
        losers.ShouldAllBe(p => p!["seesItNow"]!.GetValue<bool>() && !p["wouldSeeIt"]!.GetValue<bool>() && p["lostRoles"]!.AsArray().Count > 0 && p["userId"]!.GetValue<int>() != _personId);
        (await _api.GetAsync(_viewer, $"/api/v2/projects/{_world.ProjectId}")).Status.ShouldBe(HttpStatusCode.OK, "asking changes nothing");

        (await _api.GetAsync(_projectOwner, $"{access}/changes")).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await _api.GetAsync(_projectOwner, $"{access}/people?take=501")).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await _api.GetAsync(_viewer, $"{access}/people")).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await _api.GetAsync(_viewer, $"{access}/changes?access=open")).Status.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task AProjectOwner_FindsSomebodyOutsideTheSpace_ByTheWholeUserNameOnly(Credential credential)
    {
        var candidates = $"/api/v2/projects/{_world.ProjectId}/access/candidates";

        var found = await SendAsync(_projectOwner, credential, HttpMethod.Get, $"{candidates}?keyword={_personName.ToUpperInvariant()}");
        var missed = await SendAsync(_projectOwner, credential, HttpMethod.Get, $"{candidates}?keyword={_personName[..^1]}");

        found.Status.ShouldBe(HttpStatusCode.OK, found.Raw);
        var person = found.Data!["items"]!.AsArray().Single()!;
        (person["userId"]!.GetValue<int>(), person["inSpace"]!.GetValue<bool>()).ShouldBe((_personId, false));
        (missed.Status, missed.Data!["totalCount"]!.GetValue<int>()).ShouldBe((HttpStatusCode.OK, 0), missed.Raw);
        (await SendAsync(_viewer, credential, HttpMethod.Get, $"{candidates}?keyword={_personName}")).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(_projectOwner, credential, HttpMethod.Get, $"{candidates}?take=501")).Status.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AnAiAgent_IsRefused_EvenWithTheKeyOfAnOwner()
    {
        var key = await _api.PostAsync(_projectOwner, "/api/v2/users/me/api-keys", new { purpose = $"roles e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent });
        var agent = _projectOwner with { ApiKey = key.Data!["apiKey"]!.GetValue<string>() };
        var viewer = await RoleAsync(BuiltInRoles.ProjectViewer.Name);
        var held = (await _api.GetAsync(_projectOwner, Roles)).Data!["items"]!.AsArray().Single()!["id"];

        DeliveryResponse[] answers =
        [
            await SendAsync(agent, Credential.ApiKey, HttpMethod.Post, Roles, new { userIds = new[] { _personId }, userRoleId = viewer, allEnvironments = true }),
            await SendAsync(agent, Credential.ApiKey, HttpMethod.Put, $"{Roles}/{held}", new { userRoleId = viewer, allEnvironments = true }),
            await SendAsync(agent, Credential.ApiKey, HttpMethod.Delete, $"{Roles}/{held}")
        ];

        answers.ShouldAllBe(answer => answer.Status == HttpStatusCode.Forbidden && answer.Body!["errorKind"]!.GetValue<string>() == "HumanOnlyOperation");
        (await SeesProjectAsync()).ShouldBeFalse();
    }

    private Task<DeliveryResponse> GiveAsync(DeliveryCaller caller, int userRoleId) => SendAsync(caller, Credential.Jwt, HttpMethod.Post, Roles, new { userIds = new[] { _personId }, userRoleId, allEnvironments = true });

    private Task<DeliveryResponse> SendAsync(DeliveryCaller caller, Credential credential, HttpMethod method, string path, object body = null) => _api.SendAsync(caller, credential, 1, method, path, body);

    private async Task<bool> SeesProjectAsync() => (await _api.GetAsync(_person, $"/api/v2/projects/{_world.ProjectId}")).Status == HttpStatusCode.OK;

    private async Task<int> RoleAsync(string name)
    {
        var id = 0;
        await fixture.Run<IRepository>(async repository => id = await repository.QueryNoTracking<UserRole>(r => r.Name == name).Select(r => r.Id).SingleAsync());

        return id;
    }
}
