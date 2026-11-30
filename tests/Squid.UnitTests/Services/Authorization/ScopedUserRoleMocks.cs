using System.Linq;
using Squid.Core.Services.Authorization;
using Squid.Message.Models.Authorization;

namespace Squid.UnitTests.Services.Authorization;

/// <summary>
/// Lets tests keep arranging roles (<c>GetByTeamIdsAsync</c>) and each role's scope (<c>Get*ScopeAsync</c>) one by one, and serves them
/// through <see cref="IScopedUserRoleDataProvider.GetWithScopesByTeamIdsAsync"/>, which is what <see cref="AuthorizationService"/> reads.
/// A scope list left un-arranged reads as empty (unrestricted). The real one-query loader is covered in the integration tier.
/// </summary>
public static class ScopedUserRoleMocks
{
    public static Mock<IScopedUserRoleDataProvider> ServeRolesWithScopes(this Mock<IScopedUserRoleDataProvider> mock)
    {
        mock.Setup(x => x.GetWithScopesByTeamIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).Returns((List<int> teamIds, CancellationToken ct) => ComposeAsync(mock.Object, teamIds, ct));

        return mock;
    }

    private static async Task<List<ScopedUserRoleWithScope>> ComposeAsync(IScopedUserRoleDataProvider provider, List<int> teamIds, CancellationToken ct)
    {
        var roles = await provider.GetByTeamIdsAsync(teamIds, ct) ?? [];
        var result = new List<ScopedUserRoleWithScope>();

        foreach (var role in roles)
            result.Add(new ScopedUserRoleWithScope(role, new RoleScopeGrant(Set(await provider.GetProjectScopeAsync(role.Id, ct)), Set(await provider.GetProjectGroupScopeAsync(role.Id, ct)), Set(await provider.GetEnvironmentScopeAsync(role.Id, ct)))));

        return result;
    }

    private static HashSet<int> Set(List<int> ids) => ids?.ToHashSet() ?? [];
}
