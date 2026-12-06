using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Teams;
using Squid.Message.Commands.Authorization;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>
/// Against real Postgres: a change addressed to one team's role assignment through another team is refused before anything is written, so
/// the other team's assignment — the row and its project scope — is exactly as it was. Covers the scope change both routes share and the
/// removal of the canonical route; a removal through the assignment's own team still removes it.
/// </summary>
public class TeamRoleAssignmentOwnershipTests : IntegrationTestBase<TeamRoleAssignmentOwnershipTests>
{
    public TeamRoleAssignmentOwnershipTests() : base("TeamRoleAssignmentOwnership", "squid_it_team_role_assignment_ownership")
    {
    }

    [Fact]
    public async Task ScopeChange_ThroughAnotherTeam_IsNotFound_AndWritesNothing()
    {
        var (teamA, _, assignmentOfB) = await SeedAsync();
        var command = new UpdateRoleScopeCommand { TeamId = teamA, ScopedUserRoleId = assignmentOfB, ProjectIds = [9], EnvironmentIds = [8], ProjectGroupIds = [7] };

        var thrown = await Should.ThrowAsync<ScopedUserRoleNotFoundException>(() => Run<IUserRoleService>(s => s.UpdateRoleScopeAsync(command)));

        thrown.Message.ShouldBe($"Scoped user role {assignmentOfB} not found");
        (await ScopeOfAsync(assignmentOfB)).ShouldBe("projects [5] environments [] project groups []");
    }

    [Fact]
    public async Task Removal_ThroughAnotherTeam_IsNotFound_AndRemovesNothing()
    {
        var (teamA, _, assignmentOfB) = await SeedAsync();

        await Should.ThrowAsync<ScopedUserRoleNotFoundException>(() => Run<IUserRoleService>(s => s.RemoveTeamRoleAssignmentAsync(teamA, assignmentOfB)));

        (await AssignmentExistsAsync(assignmentOfB)).ShouldBeTrue();
        (await ScopeOfAsync(assignmentOfB)).ShouldBe("projects [5] environments [] project groups []");
    }

    [Fact]
    public async Task Removal_ThroughItsOwnTeam_RemovesTheAssignment()
    {
        var (_, teamB, assignmentOfB) = await SeedAsync();

        await Run<IUserRoleService>(s => s.RemoveTeamRoleAssignmentAsync(teamB, assignmentOfB));

        (await AssignmentExistsAsync(assignmentOfB)).ShouldBeFalse();
    }

    private async Task<(int TeamA, int TeamB, int AssignmentOfB)> SeedAsync()
    {
        var teamA = new Team { Name = "team-a", SpaceId = 1 };
        var teamB = new Team { Name = "team-b", SpaceId = 1 };
        var role = new UserRole { Name = $"role-{Guid.NewGuid():N}" };

        await Run<ITeamDataProvider, IUserRoleDataProvider>(async (teams, roles) => { await teams.AddAsync(teamA); await teams.AddAsync(teamB); await roles.AddAsync(role); });

        var assignmentOfA = new ScopedUserRole { TeamId = teamA.Id, UserRoleId = role.Id, SpaceId = 1 };
        var assignmentOfB = new ScopedUserRole { TeamId = teamB.Id, UserRoleId = role.Id, SpaceId = 1 };

        await Run<IScopedUserRoleDataProvider>(async provider => { await provider.AddAsync(assignmentOfA); await provider.AddAsync(assignmentOfB); await provider.SetProjectScopeAsync(assignmentOfB.Id, [5]); });

        return (teamA.Id, teamB.Id, assignmentOfB.Id);
    }

    private Task<bool> AssignmentExistsAsync(int id) => Run<IScopedUserRoleDataProvider, bool>(async provider => (await provider.GetByTeamIdsAsync([.. await TeamIdsAsync()])).Any(r => r.Id == id));

    private Task<List<int>> TeamIdsAsync() => Run<ITeamDataProvider, List<int>>(async teams => (await teams.GetAllBySpaceAsync(1)).Select(t => t.Id).ToList());

    private Task<string> ScopeOfAsync(int id) => Run<IScopedUserRoleDataProvider, string>(async p => $"projects [{string.Join(",", await p.GetProjectScopeAsync(id))}] environments [{string.Join(",", await p.GetEnvironmentScopeAsync(id))}] project groups [{string.Join(",", await p.GetProjectGroupScopeAsync(id))}]");
}
