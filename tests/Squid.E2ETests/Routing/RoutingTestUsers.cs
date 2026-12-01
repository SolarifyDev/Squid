using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Teams;
using Squid.E2ETests.Infrastructure;

namespace Squid.E2ETests.Routing;

/// <summary>Creates a user holding a real built-in role in each given space (through a team per space, as an operator would) and returns its JWT, or a caller with its JWT and an API key.</summary>
public static class RoutingTestUsers
{
    private const string Password = "123456";

    public static async Task<string> CreateWithRoleAsync<TTestClass>(ApiHostE2EFixture<TTestClass> fixture, BuiltInRoleDefinition role, params int[] spaceIds) => (await CreateCallerAsync(fixture, role, [], spaceIds).ConfigureAwait(false)).Jwt;

    /// <summary>A caller whose role in each space is restricted to <paramref name="projectScope"/> when it names any project.</summary>
    public static async Task<RoutingCaller> CreateCallerAsync<TTestClass>(ApiHostE2EFixture<TTestClass> fixture, BuiltInRoleDefinition role, int[] projectScope, params int[] spaceIds)
    {
        var userName = $"routing-e2e-{Guid.NewGuid():N}";
        var user = await fixture.CreateUserAsync(userName, Password).ConfigureAwait(false);
        var apiKey = $"routing-e2e-key-{Guid.NewGuid():N}";

        foreach (var spaceId in spaceIds) await fixture.Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>((teams, roles, scopedRoles) => GrantAsync(teams, roles, scopedRoles, (user.UserAccount.Id, role, spaceId, projectScope))).ConfigureAwait(false);

        await fixture.AddApiKeyAsync(user.UserAccount.Id, apiKey).ConfigureAwait(false);

        return new RoutingCaller((await fixture.LoginAsync(userName, Password).ConfigureAwait(false)).AccessToken, apiKey);
    }

    private static async Task GrantAsync(ITeamDataProvider teams, IUserRoleDataProvider roles, IScopedUserRoleDataProvider scopedRoles, (int UserId, BuiltInRoleDefinition Role, int SpaceId, int[] ProjectScope) grant)
    {
        var team = new Team { Name = $"routing-e2e-team-{grant.UserId}-{grant.SpaceId}", SpaceId = grant.SpaceId };

        await teams.AddAsync(team).ConfigureAwait(false);
        await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = grant.UserId }).ConfigureAwait(false);

        var role = await roles.GetByNameAsync(grant.Role.Name).ConfigureAwait(false) ?? await AddRoleAsync(roles, grant.Role).ConfigureAwait(false);
        var scopedRole = new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = grant.SpaceId };

        await scopedRoles.AddAsync(scopedRole).ConfigureAwait(false);

        if (grant.ProjectScope.Length > 0) await scopedRoles.SetProjectScopeAsync(scopedRole.Id, grant.ProjectScope.ToList()).ConfigureAwait(false);
    }

    private static async Task<UserRole> AddRoleAsync(IUserRoleDataProvider roles, BuiltInRoleDefinition definition)
    {
        var role = new UserRole { Name = definition.Name, IsBuiltIn = true };

        await roles.AddAsync(role).ConfigureAwait(false);
        await roles.SetPermissionsAsync(role.Id, definition.Permissions.Select(p => p.ToString()).ToList()).ConfigureAwait(false);

        return role;
    }
}
