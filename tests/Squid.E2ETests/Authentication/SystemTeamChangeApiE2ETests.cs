using System.Net;
using System.Net.Http;
using Shouldly;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Teams;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Enums;
using Xunit;

namespace Squid.E2ETests.Authentication;

/// <summary>
/// High fidelity: the production API host on a TestServer over a real, isolated Postgres database, driving the real mediator pipeline, space
/// membership, authorization middleware, team and role-assignment resolvers and space cache, through the legacy and the canonical
/// (<c>api/v2</c>) team routes with a JWT and an API key. Every request carries <c>X-Space-Id: 1</c>. A system team (space 0) holds System
/// Administrator. A Space Owner of space 1 cannot change it — its members, its role assignments (also when the legacy route names the
/// caller's own team and only the assignment is the system team's), its name, or delete it — nor create a team of no space: legacy routes
/// answer the existing permission-denied envelope (HTTP 200, code 403), canonical routes HTTP 403, and nothing is written. A non-administrator
/// holding the team permissions at system level, and a system administrator, change it as before; the Space Owner keeps changing its own
/// space's team.
/// </summary>
[Trait("Category", "E2E")]
public class SystemTeamChangeApiE2ETests : IClassFixture<ApiHostE2EFixture<SystemTeamChangeApiE2ETests>>, IAsyncLifetime
{
    public enum Caller { SpaceOwner, SystemTeamEditor, Administrator }

    private sealed record SystemTeam(int TeamId, int AssignmentId, int MemberId);

    private readonly ApiHostE2EFixture<SystemTeamChangeApiE2ETests> _fixture;

    private readonly Dictionary<Caller, RoutingCaller> _callers = new();

    private int _spaceOwnerId;
    private int _spaceOwnerTeamId;
    private int _projectViewerRoleId;

    public SystemTeamChangeApiE2ETests(ApiHostE2EFixture<SystemTeamChangeApiE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _callers[Caller.Administrator] = await IdentityTestUsers.CreateAdministratorAsync(_fixture, $"admin-{Guid.NewGuid():N}");
        _callers[Caller.SpaceOwner] = await CallerAsync(Caller.SpaceOwner);
        _callers[Caller.SystemTeamEditor] = await CallerAsync(Caller.SystemTeamEditor);

        await _fixture.Run<IUserRoleDataProvider>(async roles => _projectViewerRoleId = (await roles.GetByNameAsync(BuiltInRoles.ProjectViewer.Name)).Id);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [MemberData(nameof(EveryChange))]
    public async Task SpaceOwner_CannotChangeASystemTeam_OnLegacyOrCanonicalRoutes(TeamChange change, bool canonical, Credential credential)
    {
        var team = await SeedSystemTeamAsync();
        var attempt = AttemptOn(team.TeamId, team, change, canonical);

        var answer = await SendAsync(Caller.SpaceOwner, credential, attempt);

        ShouldBeDenied(answer, canonical, $"{change} on system team");
        await ShouldBeUnchangedAsync(team);
    }

    // The legacy routes take the assignment from the body, so naming the caller's own team does not make another team's assignment theirs.
    [Theory]
    [InlineData(TeamChange.RemoveAssignment, Credential.Jwt)]
    [InlineData(TeamChange.RemoveAssignment, Credential.ApiKey)]
    [InlineData(TeamChange.ScopeAssignment, Credential.Jwt)]
    [InlineData(TeamChange.ScopeAssignment, Credential.ApiKey)]
    public async Task SpaceOwner_CannotChangeASystemTeamsAssignment_ThroughItsOwnTeamsLegacyRoute(TeamChange change, Credential credential)
    {
        var team = await SeedSystemTeamAsync();

        var answer = await SendAsync(Caller.SpaceOwner, credential, AttemptOn(_spaceOwnerTeamId, team, change, canonical: false));

        ShouldBeDenied(answer, canonical: false, $"{change} of a system team's assignment through the caller's own team");
        await ShouldBeUnchangedAsync(team);
    }

    [Theory]
    [MemberData(nameof(EveryChangeBySystemLevelCaller))]
    public async Task SystemLevelCaller_ChangesASystemTeam_AsBefore(Caller caller, TeamChange change, bool canonical, Credential credential)
    {
        var team = await SeedSystemTeamAsync();

        var answer = await SendAsync(caller, credential, AttemptOn(team.TeamId, team, change, canonical));

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        answer.Code.ShouldBe(200, answer.Raw);
    }

    [Theory]
    [MemberData(nameof(EveryChange))]
    public async Task SpaceOwner_KeepsChangingItsOwnSpacesTeam(TeamChange change, bool canonical, Credential credential)
    {
        var team = await SeedTeamAsync(spaceId: 1);

        var answer = await SendAsync(Caller.SpaceOwner, credential, AttemptOn(team.TeamId, team, change, canonical));

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        answer.Code.ShouldBe(200, answer.Raw);
    }

    [Theory]
    [InlineData(false, Credential.Jwt)]
    [InlineData(false, Credential.ApiKey)]
    [InlineData(true, Credential.Jwt)]
    [InlineData(true, Credential.ApiKey)]
    public async Task SpaceOwner_CannotCreateATeamOfNoSpace(bool canonical, Credential credential)
    {
        var name = $"system-created-{Guid.NewGuid():N}";
        var attempt = canonical ? new TeamChangeAttempt(HttpMethod.Post, "/api/v2/teams", new { name, spaceId = 0 }) : new TeamChangeAttempt(HttpMethod.Post, "/api/teams/create", new { name, spaceId = 0 });

        var answer = await SendAsync(Caller.SpaceOwner, credential, attempt);

        ShouldBeDenied(answer, canonical, "create a team of no space");
        (await _fixture.Run<ITeamDataProvider, List<Team>>(teams => teams.GetAllBySpaceAsync(0))).ShouldNotContain(t => t.Name == name);
    }

    public static IEnumerable<object[]> EveryChange() => TeamChangeAttempts.EveryChange();

    public static IEnumerable<object[]> EveryChangeBySystemLevelCaller() =>
        from caller in new[] { Caller.SystemTeamEditor, Caller.Administrator }
        from row in EveryChange()
        select new object[] { caller }.Concat(row).ToArray();

    // ── Requests ─────────────────────────────────────────────────────────────────────────────────

    private TeamChangeAttempt AttemptOn(int routeTeamId, SystemTeam team, TeamChange change, bool canonical) => TeamChangeAttempts.For(routeTeamId, new TeamChangeSubject(team.AssignmentId, team.MemberId, _spaceOwnerId, _projectViewerRoleId), change, canonical);

    private Task<RoutingAnswer> SendAsync(Caller caller, Credential credential, TeamChangeAttempt attempt) => attempt.SendAsync(_callers[caller], _fixture.Client, credential, spaceId: 1);

    private static void ShouldBeDenied(RoutingAnswer answer, bool canonical, string what)
    {
        answer.Status.ShouldBe(canonical ? HttpStatusCode.Forbidden : HttpStatusCode.OK, $"{what}: {answer.Raw}");
        answer.Code.ShouldBe(403, $"{what}: {answer.Raw}");
        answer.Body!["missingPermission"].ShouldNotBeNull($"{what}: the existing permission-denied shape names the missing permission: {answer.Raw}");
    }

    private async Task ShouldBeUnchangedAsync(SystemTeam team)
    {
        var stored = await _fixture.Run<ITeamDataProvider, Team>(teams => teams.GetByIdAsync(team.TeamId));
        var members = await _fixture.Run<ITeamDataProvider, List<TeamMember>>(teams => teams.GetMembersByTeamIdAsync(team.TeamId));

        stored.ShouldNotBeNull("the system team must not be deleted");
        stored.Name.ShouldStartWith("system-team-");
        members.Select(m => m.UserId).ShouldBe([team.MemberId]);
        (await AssignmentsOfAsync(team.TeamId)).Select(a => (a.Id, a.SpaceId)).ShouldBe([(team.AssignmentId, (int?)null)]);
        (await AssignmentScopeAsync(team.AssignmentId)).ShouldBeEmpty("the system team's assignment must keep its scope");
    }

    private Task<List<ScopedUserRole>> AssignmentsOfAsync(int teamId) => _fixture.Run<IScopedUserRoleDataProvider, List<ScopedUserRole>>(scopedRoles => scopedRoles.GetByTeamIdsAsync([teamId]));

    private Task<List<int>> AssignmentScopeAsync(int assignmentId) => _fixture.Run<IScopedUserRoleDataProvider, List<int>>(scopedRoles => scopedRoles.GetProjectScopeAsync(assignmentId));

    // ── World ────────────────────────────────────────────────────────────────────────────────────

    private Task<SystemTeam> SeedSystemTeamAsync() => SeedTeamAsync(spaceId: 0);

    // A team holding System Administrator (system level, as the built-in administrators team does) for space 0, or Project Viewer in its space.
    private async Task<SystemTeam> SeedTeamAsync(int spaceId)
    {
        var member = await _fixture.CreateUserAsync($"member-{Guid.NewGuid():N}", IdentityTestUsers.Password);
        SystemTeam seeded = null;

        await _fixture.Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(async (teams, roles, scopedRoles) =>
        {
            var team = new Team { Name = $"{(spaceId == 0 ? "system" : "space")}-team-{Guid.NewGuid():N}", SpaceId = spaceId };
            await teams.AddAsync(team);
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = member.UserAccount.Id });

            var role = await roles.GetByNameAsync(spaceId == 0 ? BuiltInRoles.SystemAdministrator.Name : BuiltInRoles.ProjectViewer.Name);
            var assignment = new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = spaceId == 0 ? null : spaceId };
            await scopedRoles.AddAsync(assignment);

            seeded = new SystemTeam(team.Id, assignment.Id, member.UserAccount.Id);
        });

        return seeded;
    }

    private async Task<RoutingCaller> CallerAsync(Caller caller)
    {
        var userName = $"{caller}-{Guid.NewGuid():N}";
        var login = await IdentityTestUsers.CreatePersonAsync(_fixture, userName);
        var userId = await IdentityTestUsers.UserIdAsync(_fixture, userName);

        var teamId = await GrantAsync(userId, caller);

        if (caller == Caller.SpaceOwner) (_spaceOwnerId, _spaceOwnerTeamId) = (userId, teamId);

        return login;
    }

    // The Space Owner holds the built-in role in space 1; the system team editor holds only the team permissions, assigned without a space.
    private async Task<int> GrantAsync(int userId, Caller caller)
    {
        var teamId = 0;

        await _fixture.Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(async (teams, roles, scopedRoles) =>
        {
            var team = new Team { Name = $"{caller}-team-{Guid.NewGuid():N}", SpaceId = 1 };
            await teams.AddAsync(team);
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = userId });

            var role = caller == Caller.SpaceOwner ? await roles.GetByNameAsync(BuiltInRoles.SpaceOwner.Name) : await TeamEditorRoleAsync(roles);
            await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = caller == Caller.SpaceOwner ? 1 : null });

            teamId = team.Id;
        });

        return teamId;
    }

    private static async Task<UserRole> TeamEditorRoleAsync(IUserRoleDataProvider roles)
    {
        var role = new UserRole { Name = $"team-editor-{Guid.NewGuid():N}", IsBuiltIn = false };

        await roles.AddAsync(role);
        await roles.SetPermissionsAsync(role.Id, [nameof(Permission.TeamView), nameof(Permission.TeamCreate), nameof(Permission.TeamEdit), nameof(Permission.TeamDelete)]);

        return role;
    }
}
