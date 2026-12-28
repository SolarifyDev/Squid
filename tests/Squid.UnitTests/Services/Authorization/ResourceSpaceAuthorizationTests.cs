using System.Linq;
using Mediator.Net.Context;
using Mediator.Net.Contracts;
using Squid.Core.Middlewares.Authorization;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Teams;
using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.UnitTests.Services.Authorization;

/// <summary>
/// The permission of a message is evaluated in the space its resource belongs to. Driven through the authorization pipeline stage with the
/// real <see cref="AuthorizationService"/>; the resource (when it exists) lives in space 2, and "different" names space 1.
/// </summary>
public class ResourceSpaceAuthorizationTests
{
    public enum Roles { NoneInResourceSpace, PermissionInResourceSpace, PermissionOnlyInMessageSpace, Administrator, Internal }

    public enum Named { Same, Different, Absent }

    public enum Outcome { Authorized, NotFound, Denied }

    private const int ResourceSpace = 2;
    private const int OtherSpace = 1;

    private readonly Mock<ITeamDataProvider> _teams = new();
    private readonly Mock<IScopedUserRoleDataProvider> _scopedRoles = new();
    private readonly Mock<IUserRoleDataProvider> _roles = new();
    private readonly Mock<IMessageScopeTargetResolver> _targets = new();
    private readonly Mock<ICurrentUser> _currentUser = new();

    public ResourceSpaceAuthorizationTests()
    {
        _teams.Setup(t => t.GetTeamIdsByUserIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync([5]);
        _roles.Setup(r => r.GetPermissionsAsync(50, It.IsAny<CancellationToken>())).ReturnsAsync([nameof(Permission.TaskView)]);
        _roles.Setup(r => r.GetPermissionsAsync(60, It.IsAny<CancellationToken>())).ReturnsAsync([nameof(Permission.AdministerSystem)]);
        _targets.Setup(t => t.ResolveAsync(It.IsAny<object>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _scopedRoles.ServeRolesWithScopes();
    }

    [Theory]
    // Holds the permission in neither the resource's space nor the named one: refused as for a missing id.
    [InlineData(Roles.NoneInResourceSpace, Named.Same, true, Outcome.Denied)]
    [InlineData(Roles.NoneInResourceSpace, Named.Different, true, Outcome.Denied)]
    [InlineData(Roles.NoneInResourceSpace, Named.Absent, true, Outcome.Denied)]
    [InlineData(Roles.NoneInResourceSpace, Named.Same, false, Outcome.Denied)]
    [InlineData(Roles.NoneInResourceSpace, Named.Different, false, Outcome.Denied)]
    [InlineData(Roles.NoneInResourceSpace, Named.Absent, false, Outcome.Denied)]
    // Holds it where the resource lives: allowed when the message names that space or none; a named space must grant it too.
    [InlineData(Roles.PermissionInResourceSpace, Named.Same, true, Outcome.Authorized)]
    [InlineData(Roles.PermissionInResourceSpace, Named.Different, true, Outcome.Denied)]
    [InlineData(Roles.PermissionInResourceSpace, Named.Absent, true, Outcome.Authorized)]
    [InlineData(Roles.PermissionInResourceSpace, Named.Same, false, Outcome.Authorized)]
    [InlineData(Roles.PermissionInResourceSpace, Named.Different, false, Outcome.Denied)]
    [InlineData(Roles.PermissionInResourceSpace, Named.Absent, false, Outcome.Denied)]
    // Holds it only in the named space: the resource of another space is answered as not found; a missing one reaches the handler.
    [InlineData(Roles.PermissionOnlyInMessageSpace, Named.Same, true, Outcome.Denied)]
    [InlineData(Roles.PermissionOnlyInMessageSpace, Named.Different, true, Outcome.NotFound)]
    [InlineData(Roles.PermissionOnlyInMessageSpace, Named.Absent, true, Outcome.Denied)]
    [InlineData(Roles.PermissionOnlyInMessageSpace, Named.Same, false, Outcome.Denied)]
    [InlineData(Roles.PermissionOnlyInMessageSpace, Named.Different, false, Outcome.Authorized)]
    [InlineData(Roles.PermissionOnlyInMessageSpace, Named.Absent, false, Outcome.Denied)]
    // A system administrator and the internal caller reach every space.
    [InlineData(Roles.Administrator, Named.Same, true, Outcome.Authorized)]
    [InlineData(Roles.Administrator, Named.Different, true, Outcome.Authorized)]
    [InlineData(Roles.Administrator, Named.Absent, true, Outcome.Authorized)]
    [InlineData(Roles.Administrator, Named.Same, false, Outcome.Authorized)]
    [InlineData(Roles.Administrator, Named.Different, false, Outcome.Authorized)]
    [InlineData(Roles.Administrator, Named.Absent, false, Outcome.Authorized)]
    [InlineData(Roles.Internal, Named.Same, true, Outcome.Authorized)]
    [InlineData(Roles.Internal, Named.Different, true, Outcome.Authorized)]
    [InlineData(Roles.Internal, Named.Absent, true, Outcome.Authorized)]
    [InlineData(Roles.Internal, Named.Same, false, Outcome.Authorized)]
    [InlineData(Roles.Internal, Named.Different, false, Outcome.Authorized)]
    [InlineData(Roles.Internal, Named.Absent, false, Outcome.Authorized)]
    public async Task Permission_IsEvaluatedInTheResourcesSpace(Roles roles, Named named, bool resourceExists, Outcome expected)
    {
        ArrangeCaller(roles);
        ArrangeResourceSpaces(resourceExists ? [ResourceSpace] : []);

        var outcome = await OutcomeAsync(new TaskMessage { SpaceId = SpaceNamed(named), TaskId = 9 });

        outcome.ShouldBe(expected);
    }

    // A message naming space 1 whose resources sit in spaces 1 and 2; the refusal is what a missing resource would get in the named space.
    [Theory]
    [InlineData(new[] { OtherSpace, ResourceSpace }, Outcome.NotFound)]
    [InlineData(new[] { ResourceSpace }, Outcome.Denied)]
    [InlineData(new[] { OtherSpace }, Outcome.NotFound)]
    public async Task ResourcesOfTwoSpaces_AreRefused_EvenForACallerHoldingThePermissionInBoth(int[] callerSpaces, Outcome expected)
    {
        ArrangeCallerInSpaces(callerSpaces);
        ArrangeResourceSpaces([OtherSpace, ResourceSpace]);

        (await OutcomeAsync(new TaskMessage { SpaceId = OtherSpace, TaskId = 9 })).ShouldBe(expected);
    }

    [Fact]
    public async Task ResourcesOfTwoSpaces_RaiseTheTwoSpaceReason()
    {
        ArrangeCallerInSpaces([OtherSpace, ResourceSpace]);
        ArrangeResourceSpaces([OtherSpace, ResourceSpace]);

        var ex = await Should.ThrowAsync<ResourcesInSeveralSpacesException>(() => Spec().BeforeExecute(Context(new TaskMessage { SpaceId = OtherSpace, TaskId = 9 }), CancellationToken.None));

        ex.SpaceIds.ShouldBe([OtherSpace, ResourceSpace], ignoreOrder: true);
        ex.Message.ShouldBe(ResourceNotFoundException.PublicMessage);
    }

    [Theory]
    [InlineData(Roles.Administrator)]
    [InlineData(Roles.Internal)]
    public async Task AdministratorAndInternalCaller_NeverLookAtTheResourcesSpace(Roles roles)
    {
        ArrangeCaller(roles);

        await OutcomeAsync(new TaskMessage { SpaceId = OtherSpace, TaskId = 9 });

        _targets.Verify(t => t.ResolveSpacesAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// A message whose SpaceId is an int names space 0 when the request carries none (agent registration without a header or body value). It
    /// is evaluated as before: a system-level role holds the permission there and everywhere, so it is allowed whatever space its resources
    /// are in or whether they exist; a role bound to a space never applies to space 0, so it is refused, exactly as before.
    /// </summary>
    [Theory]
    [InlineData(null, true, Outcome.Authorized)]
    [InlineData(null, false, Outcome.Authorized)]
    [InlineData(ResourceSpace, true, Outcome.Denied)]
    [InlineData(ResourceSpace, false, Outcome.Denied)]
    public async Task MessageNamingSpaceZero_IsEvaluatedAsBefore(int? roleSpace, bool resourceExists, Outcome expected)
    {
        ArrangeCallerInRoleSpace(roleSpace);
        ArrangeResourceSpaces(resourceExists ? [ResourceSpace] : []);

        (await OutcomeAsync(new TaskMessage { SpaceId = 0, TaskId = 9 })).ShouldBe(expected);
    }

    private void ArrangeCallerInRoleSpace(int? roleSpace)
    {
        _currentUser.Setup(u => u.IsInternal).Returns(false);
        _currentUser.Setup(u => u.Id).Returns(1);
        _scopedRoles.Setup(s => s.GetByTeamIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync([Role(50, roleSpace)]);
    }

    [Fact]
    public async Task CallerHoldingThePermissionNowhere_IsRefusedWithoutLookingAtTheResource()
    {
        ArrangeCaller(Roles.PermissionInResourceSpace);
        _roles.Setup(r => r.GetPermissionsAsync(50, It.IsAny<CancellationToken>())).ReturnsAsync([nameof(Permission.ProjectView)]);

        (await OutcomeAsync(new TaskMessage { SpaceId = ResourceSpace, TaskId = 9 })).ShouldBe(Outcome.Denied);

        _targets.Verify(t => t.ResolveSpacesAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Grants_CarryTheSpaceTheyWereEvaluatedIn()
    {
        ArrangeCaller(Roles.PermissionInResourceSpace);
        ArrangeResourceSpaces([ResourceSpace]);
        var service = Service();

        var grants = await service.AuthorizeAsync(new MessageAuthorizationRequest(1, null, [Permission.TaskView], _ => Task.FromResult<IReadOnlyList<ResourceScopeTarget>>([])) { ResolveSpaces = _ => Task.FromResult(new ResourceSpaces([ResourceSpace], false)) });

        grants.Single().SpaceId.ShouldBe(ResourceSpace);
    }

    // ── Arrange ──────────────────────────────────────────────────────────────────────────────────

    private void ArrangeCaller(Roles roles)
    {
        _currentUser.Setup(u => u.IsInternal).Returns(roles == Roles.Internal);
        _currentUser.Setup(u => u.Id).Returns(1);
        _scopedRoles.Setup(s => s.GetByTeamIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(RolesOf(roles).ToList());
    }

    private void ArrangeCallerInSpaces(int[] spaces)
    {
        _currentUser.Setup(u => u.IsInternal).Returns(false);
        _currentUser.Setup(u => u.Id).Returns(1);
        _scopedRoles.Setup(s => s.GetByTeamIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(spaces.Select(space => Role(50, space)).ToList());
    }

    private static IEnumerable<ScopedUserRole> RolesOf(Roles roles) => roles switch
    {
        Roles.NoneInResourceSpace => [Role(50, 3)],
        Roles.PermissionInResourceSpace => [Role(50, ResourceSpace)],
        Roles.PermissionOnlyInMessageSpace => [Role(50, OtherSpace)],
        Roles.Administrator => [Role(60, null)],
        _ => []
    };

    private static ScopedUserRole Role(int userRoleId, int? spaceId) => new() { Id = 100 + userRoleId + (spaceId ?? 0), TeamId = 5, UserRoleId = userRoleId, SpaceId = spaceId };

    private void ArrangeResourceSpaces(IReadOnlyCollection<int> spaces) => _targets.Setup(t => t.ResolveSpacesAsync(It.IsAny<object>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ResourceSpaces(spaces, false));

    private static int? SpaceNamed(Named named) => named switch
    {
        Named.Same => ResourceSpace,
        Named.Different => OtherSpace,
        _ => null
    };

    private async Task<Outcome> OutcomeAsync(object message)
    {
        try
        {
            await Spec().BeforeExecute(Context(message), CancellationToken.None);
            return Outcome.Authorized;
        }
        catch (PermissionDeniedException)
        {
            return Outcome.Denied;
        }
        catch (ResourceNotFoundException)
        {
            return Outcome.NotFound;
        }
    }

    private AuthorizationService Service() => new(_teams.Object, _scopedRoles.Object, _roles.Object, ProjectAccessMocks.Reader());

    private AuthorizationSpecification<IContext<IMessage>> Spec() => new(Service(), _currentUser.Object, _targets.Object, Mock.Of<IResourceScopeContext>());

    private static IContext<IMessage> Context(object message) => Mock.Of<IContext<IMessage>>(c => c.Message == (IMessage)message);

    [RequiresPermission(Permission.TaskView)]
    private class TaskMessage : ICommand, ISpaceScoped
    {
        public int? SpaceId { get; set; }

        [ResourceScope(ResourceKind.ServerTask)]
        public int TaskId { get; set; }
    }
}
