using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Teams;
using Squid.E2ETests.Infrastructure;

namespace Squid.E2ETests.Routing;

/// <summary>A caller of the infrastructure routes: its JWT and an API key of the same user.</summary>
public sealed record InfrastructureCaller(string Jwt, string ApiKey);

/// <summary>
/// Creates a user holding a real built-in role in one space through a team, as an operator would, optionally narrowed to some environments
/// (a scoped role), and gives it both a JWT and an API key so every canonical route can be driven with either credential.
/// </summary>
public static class InfrastructureTestUsers
{
    private const string Password = "123456";

    public static async Task<InfrastructureCaller> CreateAsync<TTestClass>(ApiHostE2EFixture<TTestClass> fixture, BuiltInRoleDefinition role, int spaceId, params int[] environmentScope)
    {
        var userName = $"infra-e2e-{Guid.NewGuid():N}";
        var user = await fixture.CreateUserAsync(userName, Password).ConfigureAwait(false);
        var apiKey = $"infra-e2e-key-{Guid.NewGuid():N}";

        await fixture.Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>((teams, roles, scopedRoles) => GrantAsync(teams, roles, scopedRoles, (user.UserAccount.Id, role, spaceId, environmentScope))).ConfigureAwait(false);
        await fixture.AddApiKeyAsync(user.UserAccount.Id, apiKey).ConfigureAwait(false);

        return new InfrastructureCaller((await fixture.LoginAsync(userName, Password).ConfigureAwait(false)).AccessToken, apiKey);
    }

    private static async Task GrantAsync(ITeamDataProvider teams, IUserRoleDataProvider roles, IScopedUserRoleDataProvider scopedRoles, (int UserId, BuiltInRoleDefinition Role, int SpaceId, int[] EnvironmentScope) grant)
    {
        var team = new Team { Name = $"infra-e2e-team-{grant.UserId}-{grant.SpaceId}", SpaceId = grant.SpaceId };

        await teams.AddAsync(team).ConfigureAwait(false);
        await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = grant.UserId }).ConfigureAwait(false);

        var role = await roles.GetByNameAsync(grant.Role.Name).ConfigureAwait(false) ?? await AddRoleAsync(roles, grant.Role).ConfigureAwait(false);
        var scopedRole = new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = grant.SpaceId };

        await scopedRoles.AddAsync(scopedRole).ConfigureAwait(false);

        if (grant.EnvironmentScope.Length > 0) await scopedRoles.SetEnvironmentScopeAsync(scopedRole.Id, grant.EnvironmentScope.ToList()).ConfigureAwait(false);
    }

    private static async Task<UserRole> AddRoleAsync(IUserRoleDataProvider roles, BuiltInRoleDefinition definition)
    {
        var role = new UserRole { Name = definition.Name, IsBuiltIn = true };

        await roles.AddAsync(role).ConfigureAwait(false);
        await roles.SetPermissionsAsync(role.Id, definition.Permissions.Select(p => p.ToString()).ToList()).ConfigureAwait(false);

        return role;
    }
}
