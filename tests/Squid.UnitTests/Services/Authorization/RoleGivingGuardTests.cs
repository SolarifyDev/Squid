using System.Collections.Generic;
using System.Linq;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Identity;
using Squid.Message.Commands.Authorization;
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
    private readonly Mock<IResourceScopeResolverRegistry> _resolvers = new() { DefaultValue = DefaultValue.Mock };
    private readonly string _previousMode = Environment.GetEnvironmentVariable(UserRoleService.RoleAssignmentEnforcementEnvVar);
    private readonly RoleGivingGuard _sut;

    public RoleGivingGuardTests()
    {
        Environment.SetEnvironmentVariable(UserRoleService.RoleAssignmentEnforcementEnvVar, null);

        _currentUser.Setup(u => u.Id).Returns(Caller);
        RoleGrants("ProjectView");
        _projectAccess.Setup(p => p.GetLevelsAsync(It.IsAny<IReadOnlyList<PermissionGrants>>(), It.IsAny<IReadOnlyCollection<ResourceScopeTarget>>(), It.IsAny<CancellationToken>())).ReturnsAsync(ProjectAccessLevels.AllFollowSpace);
        CallerHolds();

        _sut = new RoleGivingGuard(_currentUser.Object, _authorizationService.Object, _scopedRoles.Object, _roles.Object, _resolvers.Object, _projectAccess.Object);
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

    // Nobody decided about one project before, so the setting, which keeps how roles were given before the rule, has nothing to keep here.
    [Theory]
    [InlineData(null)]
    [InlineData("strict")]
    [InlineData("warn")]
    [InlineData("off")]
    public async Task DecidingAboutOneProject_IsHeldToTheRule_WhateverIsPublished(string mode)
    {
        Environment.SetEnvironmentVariable(UserRoleService.RoleAssignmentEnforcementEnvVar, mode);

        CallerHoldsAt(RoleScopeGrant.Everything with { ProjectIds = new HashSet<int> { 5 } }, Permission.ProjectAccessEdit);
        await Should.NotThrowAsync(() => ChangeAccessAsync(ProjectAccess.Private));
        (await Should.ThrowAsync<PermissionDeniedException>(() => ChangeAccessAsync(ProjectAccess.Open), "opening needs what every member will see")).Permission.ShouldBe(Permission.ProjectView);
        await Should.ThrowAsync<PermissionDeniedException>(GiveOnProjectAsync, "a role that gives more than the caller holds");

        CallerHoldsAt(RoleScopeGrant.Everything with { ProjectIds = new HashSet<int> { 5 }, EnvironmentIds = new HashSet<int> { 8 } }, Enum.GetValues<Permission>().Except([Permission.AdministerSystem]).ToArray());
        await Should.ThrowAsync<PermissionDeniedException>(() => ChangeAccessAsync(ProjectAccess.Private), "held in one environment only");
        await Should.ThrowAsync<PermissionDeniedException>(() => ChangeAccessAsync(ProjectAccess.Open), "held in one environment only");
        await Should.ThrowAsync<PermissionDeniedException>(GiveOnProjectAsync, "given in every environment, held in one");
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

    private Task GiveOnProjectAsync() => _sut.EnsureMayGiveOnProjectAsync(new UserRole { Id = 9, Name = "a role" }, 1, new UpdateRoleScopeCommand { ProjectIds = [5] }, CancellationToken.None);

    private Task ChangeAccessAsync(ProjectAccess access) => _sut.EnsureMayChangeAccessAsync(5, 1, access, CancellationToken.None);

    private Task ShouldGiveAsync(bool allowed) => allowed ? Should.NotThrowAsync(GiveAsync) : Should.ThrowAsync<PermissionDeniedException>(GiveAsync);

    private void RoleGrants(params string[] permissions) => _roles.Setup(r => r.GetPermissionsAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(permissions.ToLookup(_ => 9, name => name));

    private void CallerHolds(params Permission[] held) => CallerHoldsAt(RoleScopeGrant.Everything, held);

    private void CallerHoldsAt(RoleScopeGrant scope, params Permission[] held) => _authorizationService
        .Setup(a => a.LoadRoleGrantsAsync(Caller, It.IsAny<CancellationToken>()))
        .ReturnsAsync(new CallerGrants((_, asked) => asked.Select(p => held.Contains(p) ? new PermissionGrants(p, [scope]) : PermissionGrants.Denied(p, "not held")).ToList(), _ => false));
}
