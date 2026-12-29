using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Teams;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Authorization;
using Squid.Message.Enums;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>
/// Against real Postgres through the real <see cref="IUserRoleService"/>: a space team's roles are assigned only in its own space, a system
/// team's in any space or at system level, and a scope names only projects, environments and project groups of the assignment's space. A
/// refusal writes nothing; a system administrator may still assign anything; an assignment already breaking the rule keeps loading.
/// </summary>
public class TeamRoleAssignmentSpaceTests : IntegrationTestBase<TeamRoleAssignmentSpaceTests>
{
    private const int CallerId = 42;
    private const int AdministratorId = 77;

    public TeamRoleAssignmentSpaceTests() : base("TeamRoleAssignmentSpace", "squid_it_team_role_assignment_space")
    {
    }

    private sealed class FixedCurrentUser(int id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => "integration-test-user";
        public bool IsInternal => false;
    }

    [Fact]
    public async Task Assign_SpaceTeam_InAnotherSpace_IsRefused_AndWritesNothing()
    {
        var team = await AddTeamAsync(1);
        var role = await AddHeldRoleAsync(Permission.ProjectView);

        var thrown = await Should.ThrowAsync<RoleAssignmentInAnotherSpaceException>(() => AssignAsync(CallerId, team, role, 2));

        thrown.Message.ShouldBe($"Team {team} belongs to space 1; its roles can only be assigned in space 1, not in space 2");
        (await AssignmentsOfAsync(team)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Assign_SpaceTeam_AtSystemLevel_IsRefused_AndWritesNothing()
    {
        var team = await AddTeamAsync(1);
        var role = await AddHeldRoleAsync(Permission.TeamView, Permission.TeamEdit);

        var thrown = await Should.ThrowAsync<SystemRoleAssignmentToSpaceTeamException>(() => AssignAsync(CallerId, team, role, null));

        thrown.Message.ShouldBe($"Team {team} belongs to space 1; its roles can only be assigned in space 1, not at system level");
        (await AssignmentsOfAsync(team)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Assign_SpaceTeam_InItsOwnSpace_IsWritten()
    {
        var team = await AddTeamAsync(1);
        var role = await AddHeldRoleAsync(Permission.ProjectView);

        var assigned = await AssignAsync(CallerId, team, role, 1);

        assigned.SpaceId.ShouldBe(1);
        (await AssignmentsOfAsync(team)).Select(a => a.SpaceId).ShouldBe([1]);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(null)]
    public async Task Assign_SystemTeam_InAnySpaceOrAtSystemLevel_IsWritten(int? spaceId)
    {
        var team = await AddTeamAsync(0);
        var role = await AddHeldRoleAsync(Permission.TeamView, Permission.TeamEdit);

        var assigned = await AssignAsync(CallerId, team, role, spaceId);

        assigned.SpaceId.ShouldBe(spaceId);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(null)]
    public async Task Assign_ByASystemAdministrator_OutsideTheTeamSpace_IsStillWritten(int? spaceId)
    {
        await GrantAdministratorAsync();
        var team = await AddTeamAsync(1);
        var role = await AddHeldRoleAsync(Permission.TeamView, Permission.TeamEdit);

        var assigned = await AssignAsync(AdministratorId, team, role, spaceId);

        assigned.SpaceId.ShouldBe(spaceId);
    }

    [Theory]
    [InlineData(ResourceKind.Project)]
    [InlineData(ResourceKind.Environment)]
    [InlineData(ResourceKind.ProjectGroup)]
    public async Task ScopeChange_NamingAResourceOfAnotherSpace_IsRefused_AndKeepsTheScope(ResourceKind kind)
    {
        var (own, foreign) = (await SeedResourcesAsync(1), await SeedResourcesAsync(2));
        var team = await AddTeamAsync(1);
        var assignment = (await AssignAsync(CallerId, team, await AddHeldRoleAsync(Permission.ProjectView), 1)).Id;
        var command = ScopeCommand(team, assignment, kind, own, foreign);

        var thrown = await Should.ThrowAsync<RoleScopeInAnotherSpaceException>(() => ScopeAsync(CallerId, command));

        thrown.Message.ShouldBe($"{kind} ids {foreign.Of(kind)} are not in space 1, the space of the role assignment");
        (await ScopeOfAsync(assignment)).ShouldBe("projects [] environments [] project groups []");
    }

    [Theory]
    [InlineData(ResourceKind.Project)]
    [InlineData(ResourceKind.Environment)]
    [InlineData(ResourceKind.ProjectGroup)]
    public async Task Assign_LimitedToAResourceOfAnotherSpace_IsRefused_AndWritesNothing(ResourceKind kind)
    {
        var (own, foreign) = (await SeedResourcesAsync(1), await SeedResourcesAsync(2));
        var team = await AddTeamAsync(1);
        var scope = ScopeCommand(team, 0, kind, own, foreign);

        await Should.ThrowAsync<RoleScopeInAnotherSpaceException>(() => AssignAsync(CallerId, scope, 1));

        (await AssignmentsOfAsync(team)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Assign_WithItsLimits_WritesAndAnswersThem()
    {
        var own = await SeedResourcesAsync(1);
        var team = await AddTeamAsync(1);

        var assigned = await AssignAsync(CallerId, new UpdateRoleScopeCommand { TeamId = team, ProjectIds = [own.Project], EnvironmentIds = [own.Environment], ProjectGroupIds = [own.ProjectGroup] }, 1);

        (assigned.ProjectIds.Single(), assigned.EnvironmentIds.Single(), assigned.ProjectGroupIds.Single()).ShouldBe((own.Project, own.Environment, own.ProjectGroup));
        (await ScopeOfAsync(assigned.Id)).ShouldBe($"projects [{own.Project}] environments [{own.Environment}] project groups [{own.ProjectGroup}]");
    }

    [Fact]
    public async Task Assign_WithoutLists_LimitsNothing()
    {
        var team = await AddTeamAsync(1);

        var assigned = await AssignAsync(CallerId, new UpdateRoleScopeCommand { TeamId = team, ProjectIds = null, EnvironmentIds = null, ProjectGroupIds = null }, 1);

        (await ScopeOfAsync(assigned.Id)).ShouldBe("projects [] environments [] project groups []");
    }

    private async Task<Squid.Message.Models.Authorization.ScopedUserRoleDto> AssignAsync(int callerId, UpdateRoleScopeCommand limits, int spaceId)
    {
        var role = await AddHeldRoleAsync(Permission.ProjectView);

        return await RunAs(callerId, s => s.AssignRoleToTeamAsync(new AssignRoleToTeamCommand { TeamId = limits.TeamId, UserRoleId = role, SpaceId = spaceId, ProjectIds = limits.ProjectIds, EnvironmentIds = limits.EnvironmentIds, ProjectGroupIds = limits.ProjectGroupIds }));
    }

    [Fact]
    public async Task ScopeChange_NamingOwnSpaceAndUnknownResources_IsWritten()
    {
        var own = await SeedResourcesAsync(1);
        var team = await AddTeamAsync(1);
        var assignment = (await AssignAsync(CallerId, team, await AddHeldRoleAsync(Permission.ProjectView), 1)).Id;
        var command = new UpdateRoleScopeCommand { TeamId = team, ScopedUserRoleId = assignment, ProjectIds = [own.Project, 987654], EnvironmentIds = [own.Environment], ProjectGroupIds = [own.ProjectGroup] };

        await ScopeAsync(CallerId, command);

        (await ScopeOfAsync(assignment)).ShouldBe($"projects [{own.Project},987654] environments [{own.Environment}] project groups [{own.ProjectGroup}]");
    }

    [Fact]
    public async Task ScopeChange_ByASystemAdministrator_NamingAResourceOfAnotherSpace_IsStillWritten()
    {
        await GrantAdministratorAsync();
        var foreign = await SeedResourcesAsync(2);
        var team = await AddTeamAsync(1);
        var assignment = (await AssignAsync(CallerId, team, await AddHeldRoleAsync(Permission.ProjectView), 1)).Id;

        await ScopeAsync(AdministratorId, new UpdateRoleScopeCommand { TeamId = team, ScopedUserRoleId = assignment, ProjectIds = [foreign.Project] });

        (await ScopeOfAsync(assignment)).ShouldBe($"projects [{foreign.Project}] environments [] project groups []");
    }

    [Theory]
    [InlineData(2)]
    [InlineData(null)]
    public async Task ExistingAssignment_BreakingTheRule_KeepsLoading_AndItsScopeCanStillBeNarrowed(int? spaceId)
    {
        var own = await SeedResourcesAsync(spaceId ?? 1);
        var team = await AddTeamAsync(1);
        var assignment = new ScopedUserRole { TeamId = team, UserRoleId = await AddRoleAsync(Permission.TeamView, Permission.TeamEdit), SpaceId = spaceId };

        await Run<IScopedUserRoleDataProvider>(p => p.AddAsync(assignment));

        (await Run<IUserRoleService, List<Squid.Message.Models.Authorization.ScopedUserRoleDto>>(s => s.GetTeamRolesAsync(team))).Single().SpaceId.ShouldBe(spaceId);

        await ScopeAsync(CallerId, new UpdateRoleScopeCommand { TeamId = team, ScopedUserRoleId = assignment.Id, ProjectIds = [own.Project] });

        (await ScopeOfAsync(assignment.Id)).ShouldBe($"projects [{own.Project}] environments [] project groups []");
    }

    private sealed record Resources(int Project, int Environment, int ProjectGroup)
    {
        public int Of(ResourceKind kind) => kind switch { ResourceKind.Project => Project, ResourceKind.Environment => Environment, _ => ProjectGroup };
    }

    private static UpdateRoleScopeCommand ScopeCommand(int team, int assignment, ResourceKind kind, Resources own, Resources foreign) => new()
    {
        TeamId = team,
        ScopedUserRoleId = assignment,
        ProjectIds = [kind == ResourceKind.Project ? foreign.Project : own.Project],
        EnvironmentIds = [kind == ResourceKind.Environment ? foreign.Environment : own.Environment],
        ProjectGroupIds = [kind == ResourceKind.ProjectGroup ? foreign.ProjectGroup : own.ProjectGroup],
    };

    private Task<Squid.Message.Models.Authorization.ScopedUserRoleDto> AssignAsync(int callerId, int teamId, int roleId, int? spaceId) => RunAs(callerId, s => s.AssignRoleToTeamAsync(new AssignRoleToTeamCommand { TeamId = teamId, UserRoleId = roleId, SpaceId = spaceId }));

    private Task ScopeAsync(int callerId, UpdateRoleScopeCommand command) => RunAs(callerId, s => s.UpdateRoleScopeAsync(command));

    private Task<T> RunAs<T>(int callerId, Func<IUserRoleService, Task<T>> action) => Run<IUserRoleService, T>(action, b => b.RegisterInstance<ICurrentUser>(new FixedCurrentUser(callerId)).SingleInstance());

    private async Task<int> AddTeamAsync(int spaceId)
    {
        var team = new Team { Name = $"team-{Guid.NewGuid():N}", SpaceId = spaceId };

        await Run<ITeamDataProvider>(teams => teams.AddAsync(team));

        return team.Id;
    }

    private async Task<int> AddRoleAsync(params Permission[] permissions)
    {
        var role = new UserRole { Name = $"role-{Guid.NewGuid():N}" };

        await Run<IUserRoleDataProvider>(async roles => { await roles.AddAsync(role); await roles.SetPermissionsAsync(role.Id, permissions.Select(p => p.ToString()).ToList()); });

        return role.Id;
    }

    // Nobody gives more than they hold, so the caller holds what these tests give, everywhere.
    private async Task<int> AddHeldRoleAsync(params Permission[] permissions)
    {
        var roleId = await AddRoleAsync(permissions);

        await HoldEverywhereAsync(CallerId, roleId);

        return roleId;
    }

    private async Task GrantAdministratorAsync() => await HoldEverywhereAsync(AdministratorId, await AddRoleAsync(Permission.AdministerSystem));

    private async Task HoldEverywhereAsync(int userId, int roleId)
    {
        var team = new Team { Name = $"holders-{Guid.NewGuid():N}", SpaceId = 1 };

        await Run<ITeamDataProvider, IScopedUserRoleDataProvider>(async (teams, scopedRoles) =>
        {
            await teams.AddAsync(team);
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = userId });
            await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = roleId, SpaceId = null });
        });
    }

    // Built by the shared builder in space 1, then moved to the target space before anything reads them.
    private async Task<Resources> SeedResourcesAsync(int spaceId)
    {
        Resources resources = null;

        await Run<IRepository, IUnitOfWork, SquidDbContext>(async (repository, unitOfWork, db) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var lifecycle = await builder.CreateLifecycleAsync($"Lifecycle {Guid.NewGuid():N}");
            var group = await builder.CreateProjectGroupAsync($"Group {Guid.NewGuid():N}");
            var environment = await builder.CreateEnvironmentAsync($"Environment {Guid.NewGuid():N}");
            var project = await builder.CreateProjectAsync(0, 0, group.Id, lifecycle.Id, $"Project {Guid.NewGuid():N}");

            foreach (var row in new object[] { group, environment, project }) db.Entry(row).Property("SpaceId").CurrentValue = spaceId;

            await db.SaveChangesAsync();

            resources = new Resources(project.Id, environment.Id, group.Id);
        });

        return resources;
    }

    private Task<List<ScopedUserRole>> AssignmentsOfAsync(int teamId) => Run<IScopedUserRoleDataProvider, List<ScopedUserRole>>(p => p.GetByTeamIdsAsync([teamId]));

    private Task<string> ScopeOfAsync(int id) => Run<IScopedUserRoleDataProvider, string>(async p => $"projects [{string.Join(",", await p.GetProjectScopeAsync(id))}] environments [{string.Join(",", await p.GetEnvironmentScopeAsync(id))}] project groups [{string.Join(",", await p.GetProjectGroupScopeAsync(id))}]");
}
