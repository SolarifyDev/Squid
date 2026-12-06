using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Teams;
using Squid.E2ETests.Infrastructure;

namespace Squid.E2ETests.Routing;

/// <summary>
/// Callers for the identity and system controllers, created the way an operator would: every built-in role exists, an administrator holds
/// System Administrator at system level and Space Owner in space 1 through one team, a person holds no role at all. Names are given by the
/// caller so a pinned script against a fresh database stays deterministic.
/// </summary>
public static class IdentityTestUsers
{
    public const string Password = "123456";

    public static async Task<RoutingCaller> CreateAdministratorAsync<TTestClass>(ApiHostE2EFixture<TTestClass> fixture, string userName)
    {
        await fixture.Run<IUserRoleDataProvider>(EnsureBuiltInRolesAsync).ConfigureAwait(false);

        var caller = await CreatePersonAsync(fixture, userName).ConfigureAwait(false);
        var userId = (await fixture.LoginAsync(userName, Password).ConfigureAwait(false)).UserAccount.Id;

        await fixture.Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>((teams, roles, scopedRoles) => GrantAdministratorAsync(teams, roles, scopedRoles, userId)).ConfigureAwait(false);

        return caller;
    }

    public static async Task<RoutingCaller> CreatePersonAsync<TTestClass>(ApiHostE2EFixture<TTestClass> fixture, string userName)
    {
        var user = await fixture.CreateUserAsync(userName, Password).ConfigureAwait(false);
        var apiKey = $"identity-e2e-key-{Guid.NewGuid():N}";

        await fixture.AddApiKeyAsync(user.UserAccount.Id, apiKey).ConfigureAwait(false);

        return new RoutingCaller((await fixture.LoginAsync(userName, Password).ConfigureAwait(false)).AccessToken, apiKey);
    }

    public static async Task<int> UserIdAsync<TTestClass>(ApiHostE2EFixture<TTestClass> fixture, string userName) => (await fixture.LoginAsync(userName, Password).ConfigureAwait(false)).UserAccount.Id;

    private static async Task GrantAdministratorAsync(ITeamDataProvider teams, IUserRoleDataProvider roles, IScopedUserRoleDataProvider scopedRoles, int userId)
    {
        var team = new Team { Name = $"administrators-{userId}", SpaceId = 1 };

        await teams.AddAsync(team).ConfigureAwait(false);
        await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = userId }).ConfigureAwait(false);

        await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = (await roles.GetByNameAsync(BuiltInRoles.SystemAdministrator.Name).ConfigureAwait(false)).Id, SpaceId = null }).ConfigureAwait(false);
        await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = (await roles.GetByNameAsync(BuiltInRoles.SpaceOwner.Name).ConfigureAwait(false)).Id, SpaceId = 1 }).ConfigureAwait(false);
    }

    private static async Task EnsureBuiltInRolesAsync(IUserRoleDataProvider roles)
    {
        foreach (var definition in BuiltInRoles.All) await EnsureRoleAsync(roles, definition).ConfigureAwait(false);
    }

    private static async Task EnsureRoleAsync(IUserRoleDataProvider roles, BuiltInRoleDefinition definition)
    {
        if (await roles.GetByNameAsync(definition.Name).ConfigureAwait(false) != null) return;

        var role = new UserRole { Name = definition.Name, Description = definition.Description, IsBuiltIn = true };

        await roles.AddAsync(role).ConfigureAwait(false);
        await roles.SetPermissionsAsync(role.Id, definition.Permissions.Select(p => p.ToString()).ToList()).ConfigureAwait(false);
    }
}
