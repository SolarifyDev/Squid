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
/// Changing a system resource (one of no space whose kind is shared by every space, such as a system team) needs the permission at system
/// level; reading one, and every message on resources of a space, missing ids or unbound resources, is evaluated as before. Driven through the
/// authorization pipeline stage with the real <see cref="AuthorizationService"/>; every message names space 1.
/// </summary>
public class SystemResourceAuthorizationTests
{
    public enum Caller { Administrator, SystemLevel, NamedSpace, OtherSpace, Internal }

    public enum Resources { System, SystemAndNamedSpace, NamedSpace, Missing }

    public enum Outcome { Authorized, Denied, SystemLevelRequired, NotFound }

    private const int NamedSpaceId = 1;
    private const int OtherSpaceId = 2;

    private readonly Mock<ITeamDataProvider> _teams = new();
    private readonly Mock<IScopedUserRoleDataProvider> _scopedRoles = new();
    private readonly Mock<IUserRoleDataProvider> _roles = new();
    private readonly Mock<IMessageScopeTargetResolver> _targets = new();
    private readonly Mock<ICurrentUser> _currentUser = new();

    public SystemResourceAuthorizationTests()
    {
        _teams.Setup(t => t.GetTeamIdsByUserIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync([5]);
        _roles.Setup(r => r.GetPermissionsAsync(50, It.IsAny<CancellationToken>())).ReturnsAsync([nameof(Permission.TeamView), nameof(Permission.TeamEdit)]);
        _roles.Setup(r => r.GetPermissionsAsync(60, It.IsAny<CancellationToken>())).ReturnsAsync([nameof(Permission.AdministerSystem)]);
        _targets.Setup(t => t.ResolveAsync(It.IsAny<object>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _scopedRoles.ServeRolesWithScopes();
    }

    [Theory]
    // A system resource, alone or with a resource of the named space: only a caller holding the permission at system level changes it.
    [InlineData(Caller.Administrator, Resources.System, Outcome.Authorized)]
    [InlineData(Caller.SystemLevel, Resources.System, Outcome.Authorized)]
    [InlineData(Caller.NamedSpace, Resources.System, Outcome.SystemLevelRequired)]
    [InlineData(Caller.OtherSpace, Resources.System, Outcome.SystemLevelRequired)]
    [InlineData(Caller.Internal, Resources.System, Outcome.Authorized)]
    [InlineData(Caller.Administrator, Resources.SystemAndNamedSpace, Outcome.Authorized)]
    [InlineData(Caller.SystemLevel, Resources.SystemAndNamedSpace, Outcome.Authorized)]
    [InlineData(Caller.NamedSpace, Resources.SystemAndNamedSpace, Outcome.SystemLevelRequired)]
    [InlineData(Caller.OtherSpace, Resources.SystemAndNamedSpace, Outcome.SystemLevelRequired)]
    // A resource of the named space, and an id that matches nothing, are evaluated as before.
    [InlineData(Caller.SystemLevel, Resources.NamedSpace, Outcome.Authorized)]
    [InlineData(Caller.NamedSpace, Resources.NamedSpace, Outcome.Authorized)]
    [InlineData(Caller.OtherSpace, Resources.NamedSpace, Outcome.Denied)]
    [InlineData(Caller.Administrator, Resources.Missing, Outcome.Authorized)]
    [InlineData(Caller.SystemLevel, Resources.Missing, Outcome.Authorized)]
    [InlineData(Caller.NamedSpace, Resources.Missing, Outcome.Authorized)]
    [InlineData(Caller.OtherSpace, Resources.Missing, Outcome.Denied)]
    public async Task Command_OnASystemResource_NeedsThePermissionAtSystemLevel(Caller caller, Resources resources, Outcome expected)
    {
        ArrangeCaller(caller);
        ArrangeResources(resources);

        (await OutcomeAsync(new ChangeTeamCommand { SpaceId = NamedSpaceId, TeamId = 9 })).ShouldBe(expected);
    }

    [Theory]
    [InlineData(Caller.Administrator, Resources.System, Outcome.Authorized)]
    [InlineData(Caller.SystemLevel, Resources.System, Outcome.Authorized)]
    [InlineData(Caller.NamedSpace, Resources.System, Outcome.Authorized)]
    [InlineData(Caller.OtherSpace, Resources.System, Outcome.Denied)]
    [InlineData(Caller.NamedSpace, Resources.SystemAndNamedSpace, Outcome.Authorized)]
    [InlineData(Caller.OtherSpace, Resources.SystemAndNamedSpace, Outcome.Denied)]
    [InlineData(Caller.NamedSpace, Resources.Missing, Outcome.Authorized)]
    public async Task Request_OnASystemResource_IsEvaluatedAsBefore(Caller caller, Resources resources, Outcome expected)
    {
        ArrangeCaller(caller);
        ArrangeResources(resources);

        (await OutcomeAsync(new ReadTeamRequest { SpaceId = NamedSpaceId, TeamId = 9 })).ShouldBe(expected);
    }

    [Fact]
    public async Task TheRefusal_NamesTheMissingPermission_InTheExistingPermissionDeniedShape()
    {
        ArrangeCaller(Caller.NamedSpace);
        ArrangeResources(Resources.System);

        var ex = await Should.ThrowAsync<SystemResourceChangeDeniedException>(() => Spec().BeforeExecute(Context(new ChangeTeamCommand { SpaceId = NamedSpaceId, TeamId = 9 }), CancellationToken.None));

        ex.ShouldBeAssignableTo<PermissionDeniedException>();
        ex.Permission.ShouldBe(Permission.TeamEdit);
        ex.Message.ShouldBe("Permission denied: TeamEdit. Changing a resource shared by every space, such as a system team, requires TeamEdit granted at system level");
    }

    [Fact]
    public async Task Grants_OfASystemResourceChange_AreTheSystemLevelOnes()
    {
        _scopedRoles.Setup(s => s.GetByTeamIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync([Role(50, null), Role(50, NamedSpaceId)]);
        var request = new MessageAuthorizationRequest(1, NamedSpaceId, [Permission.TeamEdit], _ => Task.FromResult<IReadOnlyList<ResourceScopeTarget>>([])) { ResolveSpaces = _ => Task.FromResult(new ResourceSpaces([], true)), ChangesResources = true };

        var grants = await Service().AuthorizeAsync(request);

        grants.Single().Grants.Count.ShouldBe(1, "only the role assigned without a space grants the change");
        grants.Single().SpaceId.ShouldBeNull();
    }

    // ── Arrange ──────────────────────────────────────────────────────────────────────────────────

    private void ArrangeCaller(Caller caller)
    {
        _currentUser.Setup(u => u.IsInternal).Returns(caller == Caller.Internal);
        _currentUser.Setup(u => u.Id).Returns(1);
        _scopedRoles.Setup(s => s.GetByTeamIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(RolesOf(caller).ToList());
    }

    private static IEnumerable<ScopedUserRole> RolesOf(Caller caller) => caller switch
    {
        Caller.Administrator => [Role(60, null)],
        Caller.SystemLevel => [Role(50, null)],
        Caller.NamedSpace => [Role(50, NamedSpaceId)],
        Caller.OtherSpace => [Role(50, OtherSpaceId)],
        _ => []
    };

    private static ScopedUserRole Role(int userRoleId, int? spaceId) => new() { Id = 100 + userRoleId + (spaceId ?? 0), TeamId = 5, UserRoleId = userRoleId, SpaceId = spaceId };

    private void ArrangeResources(Resources resources)
    {
        var spaces = resources switch
        {
            Resources.System => new ResourceSpaces([], true),
            Resources.SystemAndNamedSpace => new ResourceSpaces([NamedSpaceId], true),
            Resources.NamedSpace => new ResourceSpaces([NamedSpaceId], false),
            _ => new ResourceSpaces([], false)
        };

        _targets.Setup(t => t.ResolveSpacesAsync(It.IsAny<object>(), It.IsAny<CancellationToken>())).ReturnsAsync(spaces);
    }

    private async Task<Outcome> OutcomeAsync(object message)
    {
        try
        {
            await Spec().BeforeExecute(Context(message), CancellationToken.None);
            return Outcome.Authorized;
        }
        catch (SystemResourceChangeDeniedException)
        {
            return Outcome.SystemLevelRequired;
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

    [RequiresPermission(Permission.TeamEdit)]
    private class ChangeTeamCommand : ICommand, ISpaceScoped
    {
        public int? SpaceId { get; set; }

        [ResourceScope(ResourceKind.Team)]
        public int TeamId { get; set; }
    }

    [RequiresPermission(Permission.TeamView)]
    private class ReadTeamRequest : IRequest, ISpaceScoped
    {
        public int? SpaceId { get; set; }

        [ResourceScope(ResourceKind.Team)]
        public int TeamId { get; set; }
    }
}
