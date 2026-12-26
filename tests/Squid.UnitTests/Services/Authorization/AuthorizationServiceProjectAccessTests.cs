using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Teams;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.UnitTests.Services.Authorization;

/// <summary>
/// Who reaches a private, an open and an ordinary project of space 1 (ids 1, 2 and 3), by the role they hold and how they hold it: through a
/// team, or given to them in person.
/// </summary>
public class AuthorizationServiceProjectAccessTests
{
    private const int User = 1;
    private const int Team = 5;
    private const int SomeRole = 50;
    private const int Private = 1;
    private const int Open = 2;
    private const int Ordinary = 3;

    private readonly Mock<ITeamDataProvider> _teams = new();
    private readonly Mock<IScopedUserRoleDataProvider> _scopedRoles = new();
    private readonly Mock<IUserRoleDataProvider> _roles = new();

    public enum Holder { SpaceOwner, SpaceOwnerOfOneGroup, WideRoleThroughTeam, WideRoleInPerson, WideRoleInEverySpace, RoleOnPrivateInPerson, RoleOnPrivateThroughTeam, RoleOnNoProjectLeft, OtherPermissionThroughTeam, OtherPermissionInEverySpace, TeamWithoutRole, TeamWithoutRoleElsewhere, SystemAdministrator, Nobody }

    [Theory]
    [InlineData(Holder.SpaceOwner, true, true, true)]
    [InlineData(Holder.SpaceOwnerOfOneGroup, false, true, true)]           // held on the projects' group: an owner of part of the space is not the space's owner
    [InlineData(Holder.WideRoleThroughTeam, false, true, true)]
    [InlineData(Holder.WideRoleInPerson, false, true, true)]
    [InlineData(Holder.RoleOnPrivateInPerson, true, false, false)]         // a guest: given one project and nothing else, open ones included
    [InlineData(Holder.RoleOnPrivateThroughTeam, true, true, false)]       // a team's member is a member of the space
    [InlineData(Holder.RoleOnNoProjectLeft, false, false, false)]
    [InlineData(Holder.OtherPermissionThroughTeam, false, true, false)]    // a member without a role that views projects still sees the open one
    [InlineData(Holder.OtherPermissionInEverySpace, false, false, false)]  // such as the account agents register with: in every space, a member of none
    [InlineData(Holder.TeamWithoutRole, false, true, false)]               // being in a team of the space makes a member, whatever the team may do
    [InlineData(Holder.TeamWithoutRoleElsewhere, false, false, false)]
    [InlineData(Holder.SystemAdministrator, true, true, true)]
    [InlineData(Holder.Nobody, false, false, false)]
    public async Task ProjectView_ReachesExactlyTheseProjects(Holder holder, bool seesPrivate, bool seesOpen, bool seesOrdinary)
    {
        var sut = Arrange(holder);

        (await MayAsync(sut, Permission.ProjectView, Private)).ShouldBe(seesPrivate, "private");
        (await MayAsync(sut, Permission.ProjectView, Open)).ShouldBe(seesOpen, "open");
        (await MayAsync(sut, Permission.ProjectView, Ordinary)).ShouldBe(seesOrdinary, "follows the space");
    }

    [Theory]
    [InlineData(Permission.ProjectView, true)]
    [InlineData(Permission.ReleaseView, true)]
    [InlineData(Permission.DeploymentView, true)]
    [InlineData(Permission.VariableView, false)]
    [InlineData(Permission.ProcessView, false)]
    [InlineData(Permission.TaskView, false)]
    [InlineData(Permission.ProjectEdit, false)]
    [InlineData(Permission.DeploymentCreate, false)]
    public async Task OpenProject_LetsMembersSeeIt_AndDoNothingElse(Permission permission, bool allowed)
    {
        (await MayAsync(Arrange(Holder.OtherPermissionThroughTeam), permission, Open)).ShouldBe(allowed);
    }

    [Fact]
    public async Task PrivateProject_IsAnsweredAsMissing_ToAWideRole()
    {
        var sut = Arrange(Holder.WideRoleThroughTeam);

        await Should.ThrowAsync<PrivateProjectException>(() => sut.AuthorizeAsync(Message(Permission.ProjectView, Private)));
        await Should.NotThrowAsync(() => sut.AuthorizeAsync(Message(Permission.ProjectView, Ordinary)));
    }

    [Theory]
    [InlineData(Holder.WideRoleThroughTeam, true, true)]
    [InlineData(Holder.RoleOnPrivateInPerson, true, true)]
    [InlineData(Holder.SpaceOwner, true, false)]              // sees everything, so the handler may say what is missing
    [InlineData(Holder.SystemAdministrator, true, false)]
    [InlineData(Holder.WideRoleThroughTeam, false, false)]    // without a private project nothing changes
    public async Task WhatDoesNotExist_IsAnsweredLikeAPrivateProject(Holder holder, bool privateExists, bool answeredHere)
    {
        var sut = privateExists ? Arrange(holder) : ArrangeWithoutAccessSettings(holder);
        var request = new MessageAuthorizationRequest(User, 1, [Permission.ProjectView], _ => Task.FromResult<IReadOnlyList<ResourceScopeTarget>>([])) { NamesMissing = _ => Task.FromResult(true) };

        var answer = await Record.ExceptionAsync(() => sut.AuthorizeAsync(request));

        (answer is PrivateProjectException).ShouldBe(answeredHere);
        if (!answeredHere) answer.ShouldBeNull();
    }

    [Fact]
    public async Task WithoutPrivateOrOpenProjects_AWideRole_IsAllowedWithoutLookingAtTheResources()
    {
        var sut = ArrangeWithoutAccessSettings(Holder.WideRoleThroughTeam);

        var grants = await sut.AuthorizeAsync(new MessageAuthorizationRequest(User, 1, [Permission.ProjectView], _ => throw new InvalidOperationException("the resources were looked at")));

        grants.ShouldHaveSingleItem().Grants.ShouldHaveSingleItem().CoversPrivateProjects.ShouldBeTrue();
    }

    // The scope of all roles in one: neither a role whose last project is gone nor an open project lifts a limit.
    [Theory]
    [InlineData(Holder.WideRoleThroughTeam, true, true, true)]
    [InlineData(Holder.RoleOnPrivateThroughTeam, false, true, true)]    // says nothing about groups; each limit is told on its own
    [InlineData(Holder.RoleOnNoProjectLeft, false, false, true)]
    [InlineData(Holder.OtherPermissionThroughTeam, false, false, false)]
    [InlineData(Holder.TeamWithoutRole, false, false, false)]
    public async Task ResourceScope_OfAllRolesTogether_IsNoWiderThanTheRoles(Holder holder, bool everyProject, bool everyGroup, bool everyEnvironment)
    {
        var scope = await Arrange(holder).GetResourceScopeAsync(new ResourceScopeRequest { UserId = User, Permission = Permission.ProjectView, SpaceId = 1 });

        scope.IsProjectUnrestricted.ShouldBe(everyProject);
        scope.IsProjectGroupUnrestricted.ShouldBe(everyGroup);
        scope.IsEnvironmentUnrestricted.ShouldBe(everyEnvironment);
    }

    // An import reads and writes the whole space and names no project. It needs a role that no private project of that space is hidden from; without one, nothing changes.
    [Theory]
    [InlineData(Holder.SpaceOwner, 1, true)]
    [InlineData(Holder.SystemAdministrator, 1, true)]
    [InlineData(Holder.SpaceOwnerOfOneGroup, 1, false)]
    [InlineData(Holder.WideRoleThroughTeam, 1, false)]
    [InlineData(Holder.WideRoleInPerson, 1, false)]
    [InlineData(Holder.WideRoleInEverySpace, 1, false)]
    [InlineData(Holder.RoleOnPrivateInPerson, 1, false)]      // reaches this one, and nobody says it is the only one
    [InlineData(Holder.OtherPermissionThroughTeam, 1, false)]
    [InlineData(Holder.WideRoleThroughTeam, 2, true)]         // the private project is in another space
    [InlineData(Holder.WideRoleInEverySpace, 2, true)]
    [InlineData(Holder.SpaceOwnerOfOneGroup, null, true)]     // no private project anywhere: a limited role may, as before
    [InlineData(Holder.RoleOnPrivateInPerson, null, true)]
    [InlineData(Holder.OtherPermissionThroughTeam, null, false)]
    public async Task ActingOnEveryProject_NeedsARoleNoPrivateProjectIsHiddenFrom(Holder holder, int? spaceWithAPrivateProject, bool allowed)
    {
        Arrange(holder);
        var sut = new AuthorizationService(_teams.Object, _scopedRoles.Object, _roles.Object, spaceWithAPrivateProject is { } spaceId ? ProjectAccessMocks.Reader([], (Private, spaceId, ProjectAccess.Private)) : ProjectAccessMocks.Reader());
        var message = new MessageAuthorizationRequest(User, 1, [Permission.ProjectView], _ => Task.FromResult<IReadOnlyList<ResourceScopeTarget>>([])) { ActsOnEveryProject = true };

        ((await Record.ExceptionAsync(() => sut.AuthorizeAsync(message))) is null).ShouldBe(allowed, "asked by a message");
        (await sut.CheckPermissionAsync(new PermissionCheckRequest { UserId = User, Permission = Permission.ProjectView, SpaceId = 1, ActsOnEveryProject = true })).IsAuthorized.ShouldBe(allowed, "asked by a background job");
    }

    // The only private project is in space 2. A role held in space 1 never meets it; one held in every space does.
    [Theory]
    [InlineData(1, true)]
    [InlineData(null, false)]
    public async Task PrivateProjectOfAnotherSpace_LimitsOnlyARoleHeldThereToo(int? heldIn, bool coversPrivateProjects)
    {
        Arrange(Holder.WideRoleThroughTeam);
        _scopedRoles.Setup(s => s.GetWithScopesByHolderAsync(User, It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync([Held(Team, [], spaceId: heldIn)]);

        var sut = new AuthorizationService(_teams.Object, _scopedRoles.Object, _roles.Object, ProjectAccessMocks.Reader([], (Private, 2, ProjectAccess.Private)));
        var grants = await sut.GetScopeGrantsAsync(new ResourceScopeRequest { UserId = User, Permission = Permission.ProjectView, SpaceId = 1 });

        grants.ShouldHaveSingleItem().CoversPrivateProjects.ShouldBe(coversPrivateProjects);
    }

    private static MessageAuthorizationRequest Message(Permission permission, int projectId) => new(User, 1, [permission], _ => Task.FromResult<IReadOnlyList<ResourceScopeTarget>>([Target(projectId)])) { ResolveTargetsWithout = (hidden, _) => Task.FromResult<IReadOnlyList<ResourceScopeTarget>>(hidden.Contains(projectId) ? [] : [Target(projectId)]) };

    private static ResourceScopeTarget Target(int projectId) => new(projectId, 10);

    private static async Task<bool> MayAsync(AuthorizationService sut, Permission permission, int projectId) => (await sut.CheckPermissionAsync(new PermissionCheckRequest { UserId = User, Permission = permission, SpaceId = 1, Targets = [Target(projectId)] })).IsAuthorized;

    private AuthorizationService Arrange(Holder holder)
    {
        var held = HeldBy(holder);
        var permissions = holder switch { Holder.SystemAdministrator => nameof(Permission.AdministerSystem), Holder.OtherPermissionThroughTeam or Holder.OtherPermissionInEverySpace => nameof(Permission.FeedView), _ => nameof(Permission.ProjectView) };

        _teams.Setup(t => t.GetTeamIdsByUserIdAsync(User, It.IsAny<CancellationToken>())).ReturnsAsync(held?.Role.TeamId is null && !IsTeamWithoutRole(holder) ? [] : [Team]);
        _scopedRoles.Setup(s => s.GetWithScopesByHolderAsync(User, It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(held == null ? [] : [held]);
        _roles.Setup(r => r.GetPermissionsAsync(SomeRole, It.IsAny<CancellationToken>())).ReturnsAsync([permissions]);

        return new AuthorizationService(_teams.Object, _scopedRoles.Object, _roles.Object, ProjectAccessMocks.Reader(holder switch { Holder.TeamWithoutRole => [1], Holder.TeamWithoutRoleElsewhere => [2], _ => [] }, (Private, 1, ProjectAccess.Private), (Open, 1, ProjectAccess.Open)));
    }

    private static bool IsTeamWithoutRole(Holder holder) => holder is Holder.TeamWithoutRole or Holder.TeamWithoutRoleElsewhere;

    private AuthorizationService ArrangeWithoutAccessSettings(Holder holder)
    {
        Arrange(holder);

        return new AuthorizationService(_teams.Object, _scopedRoles.Object, _roles.Object, ProjectAccessMocks.Reader());
    }

    private static ScopedUserRoleWithScope HeldBy(Holder holder) => holder switch
    {
        Holder.SpaceOwner => Held(Team, []) with { IsSpaceOwner = true },
        Holder.SpaceOwnerOfOneGroup => new ScopedUserRoleWithScope(new ScopedUserRole { TeamId = Team, UserRoleId = SomeRole, SpaceId = 1 }, new RoleScopeGrant(new HashSet<int>(), new HashSet<int> { 10 }, new HashSet<int>())) { IsSpaceOwner = true },
        Holder.WideRoleThroughTeam or Holder.OtherPermissionThroughTeam => Held(Team, []),
        Holder.WideRoleInPerson => Held(null, []),
        Holder.RoleOnPrivateInPerson => Held(null, [Private], limited: true),
        Holder.RoleOnPrivateThroughTeam => Held(Team, [Private]),
        Holder.RoleOnNoProjectLeft => Held(null, [], limited: true),
        Holder.SystemAdministrator or Holder.OtherPermissionInEverySpace or Holder.WideRoleInEverySpace => Held(Team, [], spaceId: null),
        _ => null
    };

    private static ScopedUserRoleWithScope Held(int? teamId, HashSet<int> projects, bool limited = false, int? spaceId = 1) => new(new ScopedUserRole { TeamId = teamId, UserId = teamId == null ? User : null, UserRoleId = SomeRole, SpaceId = spaceId, LimitedToProjects = limited }, new RoleScopeGrant(projects, new HashSet<int>(), new HashSet<int>()) { LimitedToProjects = limited });
}
