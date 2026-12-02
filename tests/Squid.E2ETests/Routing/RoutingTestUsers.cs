using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Teams;
using Squid.E2ETests.Infrastructure;

namespace Squid.E2ETests.Routing;

/// <summary>Creates a user holding a real built-in role in each given space (through a team per space, as an operator would) and returns its JWT.</summary>
public static class RoutingTestUsers
{
    private const string Password = "123456";

    public static async Task<string> CreateWithRoleAsync<TTestClass>(ApiHostE2EFixture<TTestClass> fixture, BuiltInRoleDefinition role, params int[] spaceIds)
    {
        var userName = $"routing-e2e-{Guid.NewGuid():N}";
        var user = await fixture.CreateUserAsync(userName, Password).ConfigureAwait(false);

        foreach (var spaceId in spaceIds) await fixture.Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>((teams, roles, scopedRoles) => GrantAsync(teams, roles, scopedRoles, (user.UserAccount.Id, role, spaceId))).ConfigureAwait(false);

        return (await fixture.LoginAsync(userName, Password).ConfigureAwait(false)).AccessToken;
    }

    private static async Task GrantAsync(ITeamDataProvider teams, IUserRoleDataProvider roles, IScopedUserRoleDataProvider scopedRoles, (int UserId, BuiltInRoleDefinition Role, int SpaceId) grant)
    {
        var team = new Team { Name = $"routing-e2e-team-{grant.UserId}-{grant.SpaceId}", SpaceId = grant.SpaceId };

        await teams.AddAsync(team).ConfigureAwait(false);
        await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = grant.UserId }).ConfigureAwait(false);

        var role = await roles.GetByNameAsync(grant.Role.Name).ConfigureAwait(false) ?? await AddRoleAsync(roles, grant.Role).ConfigureAwait(false);

        await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = grant.SpaceId }).ConfigureAwait(false);
    }

    private static async Task<UserRole> AddRoleAsync(IUserRoleDataProvider roles, BuiltInRoleDefinition definition)
    {
        var role = new UserRole { Name = definition.Name, IsBuiltIn = true };

        await roles.AddAsync(role).ConfigureAwait(false);
        await roles.SetPermissionsAsync(role.Id, definition.Permissions.Select(p => p.ToString()).ToList()).ConfigureAwait(false);

        return role;
    }
}
