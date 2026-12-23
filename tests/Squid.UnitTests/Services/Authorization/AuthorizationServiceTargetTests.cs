using System.Linq;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Teams;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.UnitTests.Services.Authorization;

/// <summary>
/// Targets on a permission check: every target must be covered by ONE role granting the permission. Role A and role B both grant
/// DeploymentCreate in space 1; their scopes vary per case ("-" = unrestricted). Projects 1 and 2 sit in groups 10 and 20.
/// </summary>
public class AuthorizationServiceTargetTests
{
    private readonly Mock<ITeamDataProvider> _teams = new();
    private readonly Mock<IScopedUserRoleDataProvider> _scopedRoles = new();
    private readonly Mock<IUserRoleDataProvider> _roles = new();
    private readonly AuthorizationService _sut;

    public AuthorizationServiceTargetTests()
    {
        _sut = new AuthorizationService(_teams.Object, _scopedRoles.ServeRolesWithScopes().Object, _roles.Object, ProjectAccessMocks.Reader());

        _teams.Setup(t => t.GetTeamIdsByUserIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync([5]);
        _scopedRoles.Setup(s => s.GetByTeamIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync([new ScopedUserRole { Id = 100, TeamId = 5, UserRoleId = 50, SpaceId = 1 }, new ScopedUserRole { Id = 101, TeamId = 5, UserRoleId = 50, SpaceId = 1 }]);
        _roles.Setup(r => r.GetPermissionsAsync(50, It.IsAny<CancellationToken>())).ReturnsAsync([nameof(Permission.DeploymentCreate)]);
    }

    [Theory]
    // No targets: space-level check, unchanged.
    [InlineData("1|-|100", "2|-|200", "", true)]
    // One target covered by one role.
    [InlineData("1|-|100", "2|-|200", "1,10,100", true)]
    [InlineData("1|-|100", "2|-|200", "2,20,200", true)]
    // Covered only by the two roles together: project from A, environment from B.
    [InlineData("1|-|100", "2|-|200", "1,10,200", false)]
    // Several targets: each must be covered (by any role).
    [InlineData("1|-|100", "2|-|200", "1,10,100;2,20,200", true)]
    [InlineData("1|-|100", "2|-|200", "1,10,100;2,20,100", false)]
    // A group-scoped role covers the group's projects.
    [InlineData("-|10|-", "-|-|200", "1,10,100", true)]
    [InlineData("-|10|-", "-|-|200", "2,20,100", false)]
    // Unrestricted roles: every target.
    [InlineData("-|-|-", "-|-|-", "1,10,100;2,20,200;-,10,-;-,-,300", true)]
    public async Task EveryTarget_MustBeCoveredByOneGrantingRole(string roleA, string roleB, string targets, bool expected)
    {
        ArrangeScope(100, roleA);
        ArrangeScope(101, roleB);

        var result = await _sut.CheckPermissionAsync(new PermissionCheckRequest { UserId = 1, Permission = Permission.DeploymentCreate, SpaceId = 1, Targets = ParseTargets(targets) });

        result.IsAuthorized.ShouldBe(expected, customMessage: result.Reason);
    }

    [Fact]
    public async Task LegacyFields_AreCheckedTogetherWithTargets()
    {
        ArrangeScope(100, "1|-|100");
        ArrangeScope(101, "1|-|100");

        var result = await _sut.CheckPermissionAsync(new PermissionCheckRequest { UserId = 1, Permission = Permission.DeploymentCreate, SpaceId = 1, EnvironmentId = 200, Targets = [new ResourceScopeTarget(1, 10, 100)] });

        result.IsAuthorized.ShouldBeFalse();
    }

    [Fact]
    public async Task ScopeGrants_OnePerGrantingRole()
    {
        ArrangeScope(100, "1|-|100");
        ArrangeScope(101, "-|10|-");

        var grants = await _sut.GetScopeGrantsAsync(new ResourceScopeRequest { UserId = 1, Permission = Permission.DeploymentCreate, SpaceId = 1 });

        grants.Select(Describe).ShouldBe(["1|-|100", "-|10|-"], ignoreOrder: true);
    }

    [Fact]
    public async Task ScopeGrants_NothingGranted_IsEmpty()
    {
        _teams.Setup(t => t.GetTeamIdsByUserIdAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync([]);

        (await _sut.GetScopeGrantsAsync(new ResourceScopeRequest { UserId = 1, Permission = Permission.ProjectDelete, SpaceId = 1 })).ShouldBeEmpty();
        (await _sut.GetScopeGrantsAsync(new ResourceScopeRequest { UserId = 2, Permission = Permission.DeploymentCreate, SpaceId = 1 })).ShouldBeEmpty();
    }

    [Fact]
    public async Task ScopeGrants_SystemAdministrator_IsUnrestricted()
    {
        _scopedRoles.Setup(s => s.GetByTeamIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync([new ScopedUserRole { Id = 100, TeamId = 5, UserRoleId = 60, SpaceId = null }]);
        _roles.Setup(r => r.GetPermissionsAsync(60, It.IsAny<CancellationToken>())).ReturnsAsync([nameof(Permission.AdministerSystem)]);

        var grants = await _sut.GetScopeGrantsAsync(new ResourceScopeRequest { UserId = 1, Permission = Permission.DeploymentCreate, SpaceId = 1 });

        grants.ShouldBe([RoleScopeGrant.Unrestricted]);
    }

    [Theory]
    [InlineData("admin", false)]
    [InlineData("-|-|-", false)]
    [InlineData("1|-|-", true)]
    [InlineData("-|-|100", true)]
    public async Task AuthorizeMessage_ResolvesTargetsOnlyWhenEveryGrantingRoleIsRestricted(string caller, bool expectResolved)
    {
        ArrangeCaller(caller);
        var resolved = 0;

        await _sut.AuthorizeAsync(new MessageAuthorizationRequest(1, 1, [Permission.DeploymentCreate, Permission.DeploymentView], _ => { resolved++; return Task.FromResult<IReadOnlyList<ResourceScopeTarget>>([new ResourceScopeTarget(1, 10, 100)]); }));

        resolved.ShouldBe(expectResolved ? 1 : 0);
        _scopedRoles.Verify(s => s.GetWithScopesByHolderAsync(It.IsAny<int>(), It.IsAny<List<int>>(), It.IsAny<CancellationToken>()), Times.Once, failMessage: "roles and scopes are loaded once for all of the message's permissions");
        _teams.Verify(t => t.GetTeamIdsByUserIdAsync(1, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AuthorizeMessage_CallerWithoutThePermission_IsRefusedBeforeAnyTargetIsResolved()
    {
        ArrangeCaller("1|-|-");
        var resolved = 0;

        var ex = await Should.ThrowAsync<PermissionDeniedException>(() => _sut.AuthorizeAsync(new MessageAuthorizationRequest(1, 1, [Permission.DeploymentCreate, Permission.ProjectDelete], _ => { resolved++; return Task.FromResult<IReadOnlyList<ResourceScopeTarget>>([]); })));

        ex.Permission.ShouldBe(Permission.ProjectDelete);
        resolved.ShouldBe(0);
    }

    [Fact]
    public async Task AuthorizeMessage_TargetOutOfScope_IsRefusedForThePermissionThatDoesNotCoverIt()
    {
        ArrangeCaller("1|-|100");

        var ex = await Should.ThrowAsync<PermissionDeniedException>(() => _sut.AuthorizeAsync(new MessageAuthorizationRequest(1, 1, [Permission.DeploymentCreate], _ => Task.FromResult<IReadOnlyList<ResourceScopeTarget>>([new ResourceScopeTarget(1, 10, 200)]))));

        ex.Permission.ShouldBe(Permission.DeploymentCreate);
    }

    private void ArrangeCaller(string caller)
    {
        if (caller == "admin")
        {
            _scopedRoles.Setup(s => s.GetByTeamIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync([new ScopedUserRole { Id = 100, TeamId = 5, UserRoleId = 60, SpaceId = null }]);
            _roles.Setup(r => r.GetPermissionsAsync(60, It.IsAny<CancellationToken>())).ReturnsAsync([nameof(Permission.AdministerSystem)]);
            return;
        }

        _scopedRoles.Setup(s => s.GetByTeamIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync([new ScopedUserRole { Id = 100, TeamId = 5, UserRoleId = 50, SpaceId = 1 }]);
        _roles.Setup(r => r.GetPermissionsAsync(50, It.IsAny<CancellationToken>())).ReturnsAsync([nameof(Permission.DeploymentCreate), nameof(Permission.DeploymentView)]);
        ArrangeScope(100, caller);
    }

    private void ArrangeScope(int scopedUserRoleId, string scope)
    {
        var parts = scope.Split('|');

        _scopedRoles.Setup(s => s.GetProjectScopeAsync(scopedUserRoleId, It.IsAny<CancellationToken>())).ReturnsAsync(Ids(parts[0]));
        _scopedRoles.Setup(s => s.GetProjectGroupScopeAsync(scopedUserRoleId, It.IsAny<CancellationToken>())).ReturnsAsync(Ids(parts[1]));
        _scopedRoles.Setup(s => s.GetEnvironmentScopeAsync(scopedUserRoleId, It.IsAny<CancellationToken>())).ReturnsAsync(Ids(parts[2]));
    }

    private static List<int> Ids(string list) => list == "-" ? [] : list.Split(',').Select(int.Parse).ToList();

    private static List<ResourceScopeTarget> ParseTargets(string targets) => targets.Length == 0 ? [] : targets.Split(';').Select(ParseTarget).ToList();

    private static ResourceScopeTarget ParseTarget(string target)
    {
        var parts = target.Split(',').Select(p => p == "-" ? (int?)null : int.Parse(p)).ToArray();

        return new ResourceScopeTarget(parts[0], parts[1], parts[2]);
    }

    private static string Describe(RoleScopeGrant grant) => $"{Join(grant.ProjectIds)}|{Join(grant.ProjectGroupIds)}|{Join(grant.EnvironmentIds)}";

    private static string Join(IReadOnlySet<int> ids) => ids.Count == 0 ? "-" : string.Join(",", ids.OrderBy(i => i));
}
