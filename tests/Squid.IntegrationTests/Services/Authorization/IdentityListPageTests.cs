using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Spaces;
using Squid.Core.Services.Teams;
using Squid.Core.Services.Teams.Exceptions;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Models.Account;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Spaces;
using Squid.Message.Models.Teams;
using Squid.Message.Requests;
using Squid.Message.Response;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>
/// The canonical pages of users, user roles, teams, team members, team role assignments and spaces against real Postgres: each page holds
/// exactly what its legacy list holds (same filters), in id order, with the full count, and an addressed team that does not exist is not
/// found. None of these resources is narrowed by role scope; the team list is the one narrowed by space.
/// </summary>
public class IdentityListPageTests : IntegrationTestBase<IdentityListPageTests>
{
    public IdentityListPageTests() : base("IdentityListPage", "squid_it_identity_list_page", AccountServiceFakes.Register)
    {
    }

    [Fact]
    public async Task UserPage_IsTheLegacyListInIdOrder_WithoutSystemAccounts()
    {
        var ids = await AddUsersAsync(("page-a", false), ("page-system", true), ("page-b", false), ("page-c", false));

        var page = await Run<IAccountService, PagedResult<UserAccountDto>>(s => s.ListAsync(Page(1, 2)));
        var all = await Run<IAccountService, PagedResult<UserAccountDto>>(s => s.ListAsync(Page(0, PagedRequest.MaxTake)));
        var legacy = await Run<IAccountService, List<UserAccountDto>>(s => s.GetAllAsync());

        all.Items.Select(u => u.Id).ShouldBe(legacy.Select(u => u.Id).Order());
        all.Items.Select(u => u.Id).ShouldContain(ids[3]);
        all.Items.Select(u => u.Id).ShouldNotContain(ids[1]);
        page.TotalCount.ShouldBe(legacy.Count);
        page.Items.Select(u => u.Id).ShouldBe(all.Items.Skip(1).Take(2).Select(u => u.Id));
    }

    [Fact]
    public async Task UserRolePage_IsTheLegacyListInIdOrder()
    {
        var ids = await AddRolesAsync("role-a", "role-b", "role-c");

        var legacy = await Run<IUserRoleService, List<UserRoleDto>>(s => s.GetAllAsync());
        var expected = legacy.Select(r => r.Id).Order().ToList();

        var page = await Run<IUserRoleService, PagedResult<UserRoleDto>>(s => s.ListAsync(Page(0, 2)));
        var rest = await Run<IUserRoleService, PagedResult<UserRoleDto>>(s => s.ListAsync(Page(2, PagedRequest.MaxTake)));

        ids.ShouldBeSubsetOf(expected);
        page.TotalCount.ShouldBe(legacy.Count);
        page.Items.Select(r => r.Id).Concat(rest.Items.Select(r => r.Id)).ShouldBe(expected);
        page.Items.Count.ShouldBe(2);
        rest.Items.Single(r => r.Id == ids[2]).Name.ShouldBe("role-c");
    }

    [Fact]
    public async Task TeamPage_HoldsTheSpacesTeamsAndTheSystemTeams_NotAnotherSpaces()
    {
        var system = await AddTeamAsync("system", 0);
        var own = await AddTeamAsync("own", 1);
        var foreign = await AddTeamAsync("foreign", 2);
        var ownToo = await AddTeamAsync("own-too", 1);

        var page = await Run<ITeamService, PagedResult<TeamDto>>(s => s.ListAsync(1, Page(0, 10)));
        var second = await Run<ITeamService, PagedResult<TeamDto>>(s => s.ListAsync(1, Page(1, 1)));
        var legacy = await Run<ITeamService, List<TeamDto>>(s => s.GetAllBySpaceAsync(1));

        page.Items.Select(t => t.Id).ShouldBe(legacy.Select(t => t.Id).Order());
        page.Items.Select(t => t.Id).ShouldContain(system);
        page.Items.Select(t => t.Id).ShouldContain(ownToo);
        page.Items.Select(t => t.Id).ShouldNotContain(foreign);
        page.TotalCount.ShouldBe(legacy.Count);
        second.Items.Select(t => t.Id).ShouldBe(page.Items.Skip(1).Take(1).Select(t => t.Id));
    }

    [Fact]
    public async Task TeamMemberPage_HoldsOnlyThatTeamsMembers_InUserIdOrder()
    {
        var team = await AddTeamAsync("members", 1);
        var other = await AddTeamAsync("other", 1);
        var users = await AddUsersAsync(("member-a", false), ("member-b", false), ("member-c", false));

        await AddMembersAsync(team, users[2], users[0], users[1]);
        await AddMembersAsync(other, users[0]);

        var page = await Run<ITeamService, PagedResult<TeamMemberDto>>(s => s.ListMembersAsync(team, Page(1, 5)));

        page.TotalCount.ShouldBe(3);
        page.Items.Select(m => m.UserId).ShouldBe([users[1], users[2]]);
        page.Items.ShouldAllBe(m => m.TeamId == team);
        page.Items[0].UserName.ShouldBe("member-b");
    }

    [Fact]
    public async Task RoleAssignmentPage_HoldsOnlyThatTeamsAssignments_WhicheverSpaceTheyGrantIn()
    {
        var team = await AddTeamAsync("assignments", 1);
        var other = await AddTeamAsync("other", 1);
        var role = (await AddRolesAsync("assigned"))[0];
        var assignments = await AddAssignmentsAsync((team, role, 1), (other, role, 1), (team, role, 2), (team, role, null));

        var page = await Run<IUserRoleService, PagedResult<ScopedUserRoleDto>>(s => s.ListTeamRoleAssignmentsAsync(team, Page(0, 2)));
        var rest = await Run<IUserRoleService, PagedResult<ScopedUserRoleDto>>(s => s.ListTeamRoleAssignmentsAsync(team, Page(2, 2)));

        page.TotalCount.ShouldBe(3);
        page.Items.Select(a => a.Id).ShouldBe([assignments[0], assignments[2]]);
        page.Items.Select(a => a.SpaceId).ShouldBe([1, 2]);
        rest.Items.Select(a => a.Id).ShouldBe([assignments[3]]);
        page.Items[0].UserRoleName.ShouldBe("assigned");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PagesOfAMissingTeam_AreNotFound(bool members)
    {
        var page = Page(0, 10);

        Func<Task> read = members ? () => Run<ITeamService>(s => s.ListMembersAsync(987654, page)) : () => Run<IUserRoleService>(s => s.ListTeamRoleAssignmentsAsync(987654, page));

        (await Should.ThrowAsync<TeamNotFoundException>(read)).TeamId.ShouldBe(987654);
    }

    [Fact]
    public async Task SpacePage_IsTheLegacyListInIdOrder()
    {
        var ids = await AddSpacesAsync("space-a", "space-b", "space-c");

        var page = await Run<ISpaceService, PagedResult<SpaceDto>>(s => s.ListAsync(Page(1, 1)));
        var all = await Run<ISpaceService, PagedResult<SpaceDto>>(s => s.ListAsync(Page(0, PagedRequest.MaxTake)));
        var legacy = await Run<ISpaceService, List<SpaceDto>>(s => s.GetAllAsync());

        all.Items.Select(s => s.Id).ShouldBe(legacy.Select(s => s.Id).Order());
        all.Items.Select(s => s.Id).ShouldContain(ids[2]);
        page.TotalCount.ShouldBe(legacy.Count);
        page.Items.Select(s => s.Id).ShouldBe(all.Items.Skip(1).Take(1).Select(s => s.Id));
    }

    // ── Seeding ──────────────────────────────────────────────────────────────

    private static PagedRequest Page(int skip, int take) => new ListPage { Skip = skip, Take = take };

    private sealed class ListPage : PagedRequest
    {
    }

    private async Task<List<int>> AddUsersAsync(params (string Name, bool IsSystem)[] users)
    {
        var entities = users.Select(u => new UserAccount { UserName = u.Name, NormalizedUserName = u.Name.ToUpperInvariant(), DisplayName = u.Name, PasswordHash = string.Empty, IsSystem = u.IsSystem }).ToList();

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) => { foreach (var user in entities) await repository.InsertAsync(user); await unitOfWork.SaveChangesAsync(); });

        return entities.Select(u => u.Id).ToList();
    }

    private async Task<List<int>> AddRolesAsync(params string[] names)
    {
        var roles = names.Select(n => new UserRole { Name = n }).ToList();

        await Run<IUserRoleDataProvider>(async provider => { foreach (var role in roles) await provider.AddAsync(role); });

        return roles.Select(r => r.Id).ToList();
    }

    private async Task<int> AddTeamAsync(string name, int spaceId)
    {
        var team = new Team { Name = name, SpaceId = spaceId };

        await Run<ITeamDataProvider>(provider => provider.AddAsync(team));

        return team.Id;
    }

    private Task AddMembersAsync(int teamId, params int[] userIds) => Run<ITeamDataProvider>(async provider => { foreach (var userId in userIds) await provider.AddMemberAsync(new TeamMember { TeamId = teamId, UserId = userId }); });

    private async Task<List<int>> AddAssignmentsAsync(params (int TeamId, int RoleId, int? SpaceId)[] assignments)
    {
        var entities = assignments.Select(a => new ScopedUserRole { TeamId = a.TeamId, UserRoleId = a.RoleId, SpaceId = a.SpaceId }).ToList();

        await Run<IScopedUserRoleDataProvider>(async provider => { foreach (var entity in entities) await provider.AddAsync(entity); });

        return entities.Select(e => e.Id).ToList();
    }

    private async Task<List<int>> AddSpacesAsync(params string[] names)
    {
        var spaces = names.Select(n => new Space { Name = n, Slug = n }).ToList();

        await Run<ISpaceDataProvider>(async provider => { foreach (var space in spaces) await provider.AddAsync(space); });

        return spaces.Select(s => s.Id).ToList();
    }
}
