using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using Mediator.Net.Context;
using Mediator.Net.Contracts;
using Squid.Core.Middlewares.Authorization;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Teams;
using Squid.Core.Settings.Authorization;
using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;

namespace Squid.UnitTests.Services.Authorization;

/// <summary>
/// Every kind that belongs to a space only, through the authorization stage with the real target resolver, resolvers, space cache and
/// authorization service over an in-memory world: resource 2 of each kind lives in space 2, resource 9 is shared by every space (a space-0
/// team). The message names space 1.
/// </summary>
public class SpaceOnlyKindAuthorizationTests
{
    public enum Caller { SpaceOne, SpaceTwo, BothSpaces, Administrator }

    public enum Outcome { Authorized, NotFound, Denied }

    private static readonly ResourceKind[] SpaceOnlyKinds = [ResourceKind.Lifecycle, ResourceKind.DeploymentAccount, ResourceKind.Certificate, ResourceKind.ExternalFeed, ResourceKind.MachinePolicy, ResourceKind.TargetTag, ResourceKind.Team, ResourceKind.ScopedUserRole, ResourceKind.LibraryVariableSet];

    private readonly Mock<IRepository> _repository = new();
    private readonly Mock<ITeamDataProvider> _teams = new();
    private readonly Mock<IScopedUserRoleDataProvider> _scopedRoles = new();
    private readonly Mock<IUserRoleDataProvider> _roles = new();

    public SpaceOnlyKindAuthorizationTests()
    {
        Seed(new Lifecycle { Id = 2, SpaceId = 2 });
        Seed(new DeploymentAccount { Id = 2, SpaceId = 2 });
        Seed(new Certificate { Id = 2, SpaceId = 2 });
        Seed(new ExternalFeed { Id = 2, SpaceId = 2 });
        Seed(new MachinePolicy { Id = 2, SpaceId = 2 });
        Seed(new TargetTag { Id = 2, SpaceId = 2 });
        Seed(new Team { Id = 2, SpaceId = 2 }, new Team { Id = 9, SpaceId = 0 }, new Team { Id = 21, SpaceId = 0 }, new Team { Id = 22, SpaceId = 0 });
        Seed(new ScopedUserRole { Id = 2, TeamId = 2, SpaceId = 2 }, new ScopedUserRole { Id = 9, TeamId = 9, SpaceId = null }, new ScopedUserRole { Id = 21, TeamId = 21, SpaceId = 1 }, new ScopedUserRole { Id = 22, TeamId = 22, SpaceId = 2 });
        Seed(new Space { Id = 1, OwnerTeamId = 21 }, new Space { Id = 2, OwnerTeamId = 22 });
        Seed(new LibraryVariableSet { Id = 2, SpaceId = 2 });

        _teams.Setup(t => t.GetTeamIdsByUserIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync([5]);
        _roles.Setup(r => r.GetPermissionsAsync(50, It.IsAny<CancellationToken>())).ReturnsAsync([nameof(Permission.FeedView)]);
        _roles.Setup(r => r.GetPermissionsAsync(60, It.IsAny<CancellationToken>())).ReturnsAsync([nameof(Permission.AdministerSystem)]);
        _scopedRoles.ServeRolesWithScopes();
    }

    public static TheoryData<ResourceKind, Caller, int, Outcome> Cases()
    {
        var data = new TheoryData<ResourceKind, Caller, int, Outcome>();

        foreach (var kind in SpaceOnlyKinds)
        {
            data.Add(kind, Caller.SpaceOne, 2, Outcome.NotFound);
            data.Add(kind, Caller.SpaceTwo, 2, Outcome.Denied);
            data.Add(kind, Caller.BothSpaces, 2, Outcome.Authorized);
            data.Add(kind, Caller.Administrator, 2, Outcome.Authorized);
            data.Add(kind, Caller.SpaceOne, 404, Outcome.Authorized);
        }

        foreach (var kind in new[] { ResourceKind.Team, ResourceKind.ScopedUserRole })
        {
            data.Add(kind, Caller.SpaceOne, 9, Outcome.Denied);
            data.Add(kind, Caller.Administrator, 9, Outcome.Authorized);
            data.Add(kind, Caller.SpaceOne, 21, Outcome.Authorized);
            data.Add(kind, Caller.SpaceOne, 22, Outcome.NotFound);
            data.Add(kind, Caller.SpaceTwo, 22, Outcome.Denied);
            data.Add(kind, Caller.BothSpaces, 22, Outcome.Authorized);
        }

        return data;
    }

    /// <summary>
    /// Space-2 resource: refused as missing for the space-1 caller, denied (as for any id) for a caller holding nothing in the named space,
    /// allowed for a caller holding the permission in both and for an administrator. A missing id is left to the handler, as before. A
    /// resource shared by every space (a system team, an assignment of one) is changed only with the permission at system level. A space's
    /// owners team of no space (21 owns space 1, 22 owns space 2), and its assignments, belong to the space it owns.
    /// </summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task SpaceOnlyKind_IsAuthorizedInItsOwnSpace(ResourceKind kind, Caller caller, int id, Outcome expected)
    {
        ArrangeCaller(caller);

        (await OutcomeAsync(SpaceOnlyMessage.Of(kind, id))).ShouldBe(expected);
    }

    private void ArrangeCaller(Caller caller)
    {
        var roles = caller switch
        {
            Caller.SpaceOne => [Role(50, 1)],
            Caller.SpaceTwo => [Role(50, 2)],
            Caller.BothSpaces => [Role(50, 1), Role(50, 2)],
            _ => new List<ScopedUserRole> { Role(60, null) }
        };

        _scopedRoles.Setup(s => s.GetByTeamIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(roles);
    }

    private static ScopedUserRole Role(int userRoleId, int? spaceId) => new() { Id = 100 + userRoleId + (spaceId ?? 0), TeamId = 5, UserRoleId = userRoleId, SpaceId = spaceId };

    private async Task<Outcome> OutcomeAsync(SpaceOnlyMessage message)
    {
        var resolvers = typeof(IResourceScopeResolver).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IResourceScopeResolver).IsAssignableFrom(t)).Select(t => (IResourceScopeResolver)Activator.CreateInstance(t, _repository.Object));
        var targets = new MessageScopeTargetResolver(new ResourceScopeResolverRegistry(resolvers), new ResourceSpaceCache(new ResourceSpaceCacheSetting()));
        var user = Mock.Of<ICurrentUser>(u => u.Id == 1 && !u.IsInternal);
        var spec = new AuthorizationSpecification<IContext<IMessage>>(new AuthorizationService(_teams.Object, _scopedRoles.Object, _roles.Object, ProjectAccessMocks.Reader()), user, targets, Mock.Of<IResourceScopeContext>());

        try
        {
            await spec.BeforeExecute(Mock.Of<IContext<IMessage>>(c => c.Message == message), CancellationToken.None);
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

    private void Seed<T>(params T[] rows) where T : class, IEntity
    {
        _repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<T, bool>>>())).Returns((Expression<Func<T, bool>> predicate) => (predicate == null ? rows.AsQueryable() : rows.AsQueryable().Where(predicate)).BuildMock());
    }

    [RequiresPermission(Permission.FeedView)]
    private class SpaceOnlyMessage : ICommand, ISpaceScoped
    {
        public int? SpaceId { get; set; } = 1;

        [ResourceScope(ResourceKind.Lifecycle)] public int? LifecycleId { get; set; }
        [ResourceScope(ResourceKind.DeploymentAccount)] public int? AccountId { get; set; }
        [ResourceScope(ResourceKind.Certificate)] public int? CertificateId { get; set; }
        [ResourceScope(ResourceKind.ExternalFeed)] public int? FeedId { get; set; }
        [ResourceScope(ResourceKind.MachinePolicy)] public int? MachinePolicyId { get; set; }
        [ResourceScope(ResourceKind.TargetTag)] public int? TargetTagId { get; set; }
        [ResourceScope(ResourceKind.Team)] public int? TeamId { get; set; }
        [ResourceScope(ResourceKind.ScopedUserRole)] public int? ScopedUserRoleId { get; set; }
        [ResourceScope(ResourceKind.LibraryVariableSet)] public int? LibraryVariableSetId { get; set; }

        public static SpaceOnlyMessage Of(ResourceKind kind, int id)
        {
            var message = new SpaceOnlyMessage();
            var property = typeof(SpaceOnlyMessage).GetProperties().Single(p => p.GetCustomAttribute<ResourceScopeAttribute>()?.Kind == kind);

            property.SetValue(message, (int?)id);

            return message;
        }
    }
}
