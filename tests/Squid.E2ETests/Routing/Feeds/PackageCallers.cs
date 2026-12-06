using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Teams;
using Squid.E2ETests.Infrastructure;

namespace Squid.E2ETests.Routing.Feeds;

/// <summary>
/// The one caller <see cref="RoutingTestUsers"/> cannot make: a System Administrator, whose role is held at system level (no space), plus Space
/// Owner of space 1 so it can call space-scoped routes too. Package stores need it.
/// </summary>
public static class PackageCallers
{
    private const string Password = "123456";

    public static async Task<RoutingCaller> AdministratorAsync<TTestClass>(ApiHostE2EFixture<TTestClass> fixture)
    {
        var userName = $"packages-e2e-admin-{Guid.NewGuid():N}";
        var apiKey = $"packages-e2e-key-{Guid.NewGuid():N}";
        var user = await fixture.CreateUserAsync(userName, Password).ConfigureAwait(false);

        await fixture.Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>((teams, roles, scopedRoles) => GrantAsync(teams, roles, scopedRoles, user.UserAccount.Id)).ConfigureAwait(false);
        await fixture.AddApiKeyAsync(user.UserAccount.Id, apiKey).ConfigureAwait(false);

        return new RoutingCaller((await fixture.LoginAsync(userName, Password).ConfigureAwait(false)).AccessToken, apiKey);
    }

    private static async Task GrantAsync(ITeamDataProvider teams, IUserRoleDataProvider roles, IScopedUserRoleDataProvider scopedRoles, int userId)
    {
        var team = new Team { Name = $"packages-e2e-administrators-{userId}", SpaceId = 1 };

        await teams.AddAsync(team).ConfigureAwait(false);
        await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = userId }).ConfigureAwait(false);

        await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = (await RoleAsync(roles, BuiltInRoles.SystemAdministrator).ConfigureAwait(false)).Id, SpaceId = null }).ConfigureAwait(false);
        await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = (await RoleAsync(roles, BuiltInRoles.SpaceOwner).ConfigureAwait(false)).Id, SpaceId = 1 }).ConfigureAwait(false);
    }

    private static async Task<UserRole> RoleAsync(IUserRoleDataProvider roles, BuiltInRoleDefinition definition)
    {
        var existing = await roles.GetByNameAsync(definition.Name).ConfigureAwait(false);

        if (existing != null) return existing;

        var role = new UserRole { Name = definition.Name, IsBuiltIn = true };

        await roles.AddAsync(role).ConfigureAwait(false);
        await roles.SetPermissionsAsync(role.Id, definition.Permissions.Select(p => p.ToString()).ToList()).ConfigureAwait(false);

        return role;
    }
}
