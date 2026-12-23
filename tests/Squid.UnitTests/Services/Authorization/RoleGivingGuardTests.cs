using System.Collections.Generic;
using System.Linq;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Identity;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.UnitTests.Support;

namespace Squid.UnitTests.Services.Authorization;

/// <summary>Who the rule is asked for, and what the published enforcement setting does to it. What it decides is tested on the database in <c>RoleGivingIntegrationTests</c>.</summary>
[Collection(GlobalStateSerialisedCollection.Name)]
public sealed class RoleGivingGuardTests : IDisposable
{
    private const int Caller = 42;

    private readonly Mock<ICurrentUser> _currentUser = new();
    private readonly Mock<IAuthorizationService> _authorizationService = new();
    private readonly Mock<IScopedUserRoleDataProvider> _scopedRoles = new();
    private readonly Mock<IUserRoleDataProvider> _roles = new();
    private readonly Mock<IProjectAccessReader> _projectAccess = new();
    private readonly string _previousMode = Environment.GetEnvironmentVariable(UserRoleService.RoleAssignmentEnforcementEnvVar);
    private readonly RoleGivingGuard _sut;

    public RoleGivingGuardTests()
    {
        Environment.SetEnvironmentVariable(UserRoleService.RoleAssignmentEnforcementEnvVar, null);

        _currentUser.Setup(u => u.Id).Returns(Caller);
        RoleGrants("ProjectView");
        _projectAccess.Setup(p => p.GetLevelsAsync(It.IsAny<IReadOnlyList<PermissionGrants>>(), It.IsAny<IReadOnlyCollection<ResourceScopeTarget>>(), It.IsAny<CancellationToken>())).ReturnsAsync(ProjectAccessLevels.AllFollowSpace);
        CallerHolds();

        _sut = new RoleGivingGuard(_currentUser.Object, _authorizationService.Object, _scopedRoles.Object, _roles.Object, Mock.Of<IResourceScopeResolverRegistry>(), _projectAccess.Object);
    }

    public void Dispose() => Environment.SetEnvironmentVariable(UserRoleService.RoleAssignmentEnforcementEnvVar, _previousMode);

    [Theory]
    [InlineData(null, true)]
    [InlineData("strict", true)]
    [InlineData("warn", false)]
    [InlineData("off", false)]
    public async Task PublishedSetting_DecidesWhetherGivingTooMuchIsRefused(string mode, bool refused)
    {
        Environment.SetEnvironmentVariable(UserRoleService.RoleAssignmentEnforcementEnvVar, mode);

        await ShouldGiveAsync(!refused);

        _authorizationService.Verify(a => a.LoadRoleGrantsAsync(Caller, It.IsAny<CancellationToken>()), Times.Exactly(mode == "off" ? 0 : 1), "off asks nothing, warn asks and logs");
    }

    [Fact]
    public async Task Refusal_NamesThePermissionThatIsNotHeld()
    {
        RoleGrants("ProjectView", "ProjectDelete");
        CallerHolds(Permission.ProjectView);

        (await Should.ThrowAsync<PermissionDeniedException>(GiveAsync)).Permission.ShouldBe(Permission.ProjectDelete);
    }

    [Theory]
    [InlineData(true, Caller, true)]
    [InlineData(false, null, false)]
    public async Task SquidItself_IsNotLimited_AndNobodyKnownHoldsNothing(bool isInternal, int? id, bool allowed)
    {
        CallerHolds(isInternal ? [] : [Permission.ProjectView, Permission.AdministerSystem]);
        _currentUser.Setup(u => u.IsInternal).Returns(isInternal);
        _currentUser.Setup(u => u.Id).Returns(id);

        await ShouldGiveAsync(allowed);
    }

    [Theory]
    [InlineData(Permission.AdministerSystem)]
    [InlineData(Permission.ProjectDelete)]
    public async Task Caller_IsReadOnce_HoweverManyTeamsHoldTheRole(Permission held)
    {
        CallerHolds(held);
        _scopedRoles.Setup(r => r.GetWithScopesByUserRoleAsync(9, It.IsAny<CancellationToken>())).ReturnsAsync(Enumerable.Range(1, 50).Select(team => new ScopedUserRoleWithScope(new ScopedUserRole { Id = team, TeamId = team, UserRoleId = 9, SpaceId = 1 }, RoleScopeGrant.Everything)).ToList());

        await _sut.EnsureMayAddPermissionsAsync(9, [Permission.ProjectDelete], CancellationToken.None);

        _authorizationService.Verify(a => a.LoadRoleGrantsAsync(Caller, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermissionAddedToARole_IsAskedAbout_WhetherATeamOrAPersonHoldsIt(bool heldByAPerson)
    {
        _scopedRoles.Setup(r => r.GetWithScopesByUserRoleAsync(9, It.IsAny<CancellationToken>())).ReturnsAsync([new ScopedUserRoleWithScope(new ScopedUserRole { TeamId = heldByAPerson ? null : 3, UserId = heldByAPerson ? 7 : null, UserRoleId = 9, SpaceId = 1 }, RoleScopeGrant.Everything)]);

        await Should.ThrowAsync<PermissionDeniedException>(() => _sut.EnsureMayAddPermissionsAsync(9, [Permission.ProjectDelete], CancellationToken.None));
    }

    [Fact]
    public async Task SystemPermissionOfARoleHeldInASpace_GrantsNothingThere_AndIsNotAskedAbout()
    {
        RoleGrants("ProjectView", "UserEdit");
        CallerHolds(Permission.ProjectView);

        await ShouldGiveAsync(true);
    }

    private Task GiveAsync() => _sut.EnsureMayGiveAsync(new UserRole { Id = 9, Name = "a role" }, 1, null, CancellationToken.None);

    private Task ShouldGiveAsync(bool allowed) => allowed ? Should.NotThrowAsync(GiveAsync) : Should.ThrowAsync<PermissionDeniedException>(GiveAsync);

    private void RoleGrants(params string[] permissions) => _roles.Setup(r => r.GetPermissionsAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(permissions.ToLookup(_ => 9, name => name));

    private void CallerHolds(params Permission[] held) => _authorizationService
        .Setup(a => a.LoadRoleGrantsAsync(Caller, It.IsAny<CancellationToken>()))
        .ReturnsAsync(new CallerGrants((_, asked) => asked.Select(p => held.Contains(p) ? new PermissionGrants(p, [RoleScopeGrant.Everything]) : PermissionGrants.Denied(p, "not held")).ToList(), _ => false));
}
