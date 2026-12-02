using System.Net;
using System.Net.Http;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Teams;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Enums;
using Xunit;
using Environment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: a team's role assignments over HTTP through the real API host (JWT and API-key authentication, MVC conventions and
/// filters, the Mediator pipeline with space membership, authorization and validation) on a TestServer over a real, isolated Postgres
/// database with two real spaces. A caller holding Space Owner (so TeamEdit) in space 1 may give a space-1 team roles in space 1 and scope
/// them to space-1 resources; giving it a role at system level, or in space 2 (even as an owner of space 2 too), or scoping it to a
/// space-2 environment, is refused with 400 on the canonical route and the same message in the envelope (code 400) on the legacy route,
/// and writes nothing. An owner of space 1 only naming space 2 stays refused with 403 by authorization. A system administrator still may.
/// </summary>
[Trait("Category", "E2E")]
public class TeamRoleAssignmentSpaceE2ETests : IClassFixture<ApiHostE2EFixture<TeamRoleAssignmentSpaceE2ETests>>, IAsyncLifetime
{
    private const int SpaceA = 1;

    private readonly ApiHostE2EFixture<TeamRoleAssignmentSpaceE2ETests> _fixture;

    private RoutingCaller _owner;
    private RoutingCaller _ownerOfBoth;
    private int _spaceB;

    public TeamRoleAssignmentSpaceE2ETests(ApiHostE2EFixture<TeamRoleAssignmentSpaceE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], SpaceA);
        _ownerOfBoth = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], SpaceA, _spaceB);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt, true)]
    [InlineData(Credential.Jwt, false)]
    [InlineData(Credential.ApiKey, true)]
    [InlineData(Credential.ApiKey, false)]
    public async Task Assign_InAnotherSpace_IsRefused_AndWritesNothing(Credential credential, bool canonical)
    {
        var team = await AddTeamAsync(SpaceA);

        var answer = await AssignAsync(_ownerOfBoth, credential, canonical, team, new { userRoleId = await RoleIdAsync(BuiltInRoles.SpaceOwner.Name), spaceId = _spaceB }, SpaceA);

        ShouldBeRefused(answer, canonical, $"Team {team} belongs to space {SpaceA}; its roles can only be assigned in space {SpaceA}, not in space {_spaceB}");
        (await AssignmentsOfAsync(team)).ShouldBeEmpty("even an owner of both spaces must never give a space-1 team a role in another space");
    }

    [Theory]
    [InlineData(Credential.Jwt, true)]
    [InlineData(Credential.ApiKey, false)]
    public async Task Assign_InASpaceTheCallerDoesNotEdit_StaysForbidden(Credential credential, bool canonical)
    {
        var team = await AddTeamAsync(SpaceA);

        var answer = await AssignAsync(_owner, credential, canonical, team, new { userRoleId = await RoleIdAsync(BuiltInRoles.SpaceOwner.Name), spaceId = _spaceB }, SpaceA);

        answer.Code.ShouldBe(403, answer.Raw);
        answer.Body!["missingPermission"]!.GetValue<string>().ShouldBe(nameof(Permission.TeamEdit));
        (await AssignmentsOfAsync(team)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(Credential.Jwt, true)]
    [InlineData(Credential.Jwt, false)]
    [InlineData(Credential.ApiKey, true)]
    [InlineData(Credential.ApiKey, false)]
    public async Task Assign_AtSystemLevel_IsRefused_AndWritesNothing(Credential credential, bool canonical)
    {
        var team = await AddTeamAsync(SpaceA);

        var answer = await AssignAsync(_owner, credential, canonical, team, new { userRoleId = await TeamManagerRoleIdAsync() }, null);

        ShouldBeRefused(answer, canonical, $"Team {team} belongs to space {SpaceA}; its roles can only be assigned in space {SpaceA}, not at system level");
        (await AssignmentsOfAsync(team)).ShouldBeEmpty("a space-1 owner must never give a space-1 team a role at system level");
    }

    [Theory]
    [InlineData(Credential.Jwt, true)]
    [InlineData(Credential.ApiKey, false)]
    public async Task Assign_InTheTeamSpace_IsWritten(Credential credential, bool canonical)
    {
        var team = await AddTeamAsync(SpaceA);

        var answer = await AssignAsync(_owner, credential, canonical, team, new { userRoleId = await RoleIdAsync(BuiltInRoles.ProjectViewer.Name) }, SpaceA);

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        answer.Code.ShouldBe(200, answer.Raw);
        answer.Data!["spaceId"]!.GetValue<int>().ShouldBe(SpaceA);
    }

    [Theory]
    [InlineData(Credential.Jwt, true)]
    [InlineData(Credential.Jwt, false)]
    [InlineData(Credential.ApiKey, true)]
    [InlineData(Credential.ApiKey, false)]
    public async Task ScopeChange_ToAnEnvironmentOfAnotherSpace_IsRefused_AndKeepsTheScope(Credential credential, bool canonical)
    {
        var team = await AddTeamAsync(SpaceA);
        var assignment = (await AssignAsync(_owner, credential, true, team, new { userRoleId = await RoleIdAsync(BuiltInRoles.ProjectViewer.Name) }, SpaceA)).Data!["id"]!.GetValue<int>();
        var foreign = await AddEnvironmentAsync(_spaceB);

        var answer = await ScopeAsync(credential, canonical, team, assignment, foreign);

        ShouldBeRefused(answer, canonical, $"Environment ids {foreign} are not in space {SpaceA}, the space of the role assignment");
        (await EnvironmentScopeOfAsync(assignment)).ShouldBeEmpty("a refused scope change writes nothing");
    }

    [Theory]
    [InlineData(Credential.Jwt, true)]
    [InlineData(Credential.ApiKey, false)]
    public async Task ScopeChange_ToAnEnvironmentOfTheAssignmentSpace_IsWritten(Credential credential, bool canonical)
    {
        var team = await AddTeamAsync(SpaceA);
        var assignment = (await AssignAsync(_owner, credential, true, team, new { userRoleId = await RoleIdAsync(BuiltInRoles.ProjectViewer.Name) }, SpaceA)).Data!["id"]!.GetValue<int>();
        var own = await AddEnvironmentAsync(SpaceA);

        var answer = await ScopeAsync(credential, canonical, team, assignment, own);

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        answer.Data!["environmentIds"]!.AsArray().Select(n => n!.GetValue<int>()).ShouldBe([own]);
    }

    [Theory]
    [InlineData(Credential.Jwt, true)]
    [InlineData(Credential.ApiKey, false)]
    public async Task Assign_ByASystemAdministrator_InAnotherSpace_IsStillWritten(Credential credential, bool canonical)
    {
        var administrator = await IdentityTestUsers.CreateAdministratorAsync(_fixture, $"admin-{Guid.NewGuid():N}");
        var team = await AddTeamAsync(SpaceA);

        var answer = await AssignAsync(administrator, credential, canonical, team, new { userRoleId = await RoleIdAsync(BuiltInRoles.SpaceOwner.Name), spaceId = _spaceB }, SpaceA);

        answer.Code.ShouldBe(200, answer.Raw);
        answer.Data!["spaceId"]!.GetValue<int>().ShouldBe(_spaceB);
    }

    private static void ShouldBeRefused(RoutingAnswer answer, bool canonical, string message)
    {
        answer.Status.ShouldBe(canonical ? HttpStatusCode.BadRequest : HttpStatusCode.OK, answer.Raw);
        answer.Code.ShouldBe(400, answer.Raw);
        answer.Body!["msg"]!.GetValue<string>().ShouldBe(message);
    }

    private Task<RoutingAnswer> AssignAsync(RoutingCaller caller, Credential credential, bool canonical, int team, object body, int? spaceId) => caller.SendAsync(_fixture.Client, credential, HttpMethod.Post, canonical ? $"/api/v2/teams/{team}/role-assignments" : $"/api/teams/{team}/roles/assign", body, spaceId);

    private Task<RoutingAnswer> ScopeAsync(Credential credential, bool canonical, int team, int assignment, int environment)
    {
        var body = new { projectIds = Array.Empty<int>(), environmentIds = new[] { environment }, projectGroupIds = Array.Empty<int>() };

        return canonical ? _owner.SendAsync(_fixture.Client, credential, HttpMethod.Put, $"/api/v2/teams/{team}/role-assignments/{assignment}/scope", body) : _owner.SendAsync(_fixture.Client, credential, HttpMethod.Post, $"/api/teams/{team}/roles/{assignment}/scope", body);
    }

    private Task<int> AddTeamAsync(int spaceId) => _fixture.Run<ITeamDataProvider, int>(async teams =>
    {
        var team = new Team { Name = $"assignment-space-{Guid.NewGuid():N}", SpaceId = spaceId };

        await teams.AddAsync(team).ConfigureAwait(false);

        return team.Id;
    });

    private async Task<int> AddEnvironmentAsync(int spaceId)
    {
        var slug = Guid.NewGuid().ToString("N");
        var environment = new Environment { Name = $"env-{slug}", Slug = $"env-{slug}", SpaceId = spaceId };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) => { await repository.InsertAsync(environment).ConfigureAwait(false); await unitOfWork.SaveChangesAsync().ConfigureAwait(false); });

        return environment.Id;
    }

    private Task<int> RoleIdAsync(string name) => _fixture.Run<IUserRoleDataProvider, int>(async roles => (await roles.GetByNameAsync(name).ConfigureAwait(false)).Id);

    // A role of permissions that apply at space and system level alike, as an administrator may have made: assignable at system level.
    private Task<int> TeamManagerRoleIdAsync() => _fixture.Run<IUserRoleDataProvider, int>(async roles =>
    {
        var role = new UserRole { Name = $"team-manager-{Guid.NewGuid():N}" };

        await roles.AddAsync(role).ConfigureAwait(false);
        await roles.SetPermissionsAsync(role.Id, [nameof(Permission.TeamView), nameof(Permission.TeamEdit)]).ConfigureAwait(false);

        return role.Id;
    });

    private Task<List<ScopedUserRole>> AssignmentsOfAsync(int team) => _fixture.Run<IScopedUserRoleDataProvider, List<ScopedUserRole>>(p => p.GetByTeamIdsAsync([team]));

    private Task<List<int>> EnvironmentScopeOfAsync(int assignment) => _fixture.Run<IScopedUserRoleDataProvider, List<int>>(p => p.GetEnvironmentScopeAsync(assignment));
}
