using System.Linq;
using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.UnitTests.Services.Authorization.Scopes;

/// <summary>
/// Every resolver against one in-memory world: groups 10/20, project 1 in group 10 and project 2 in group 20, environments 100/200. The same
/// resolvers run against Postgres in the integration tier; this tier pins what each kind resolves to and that missing ids resolve to nothing.
/// </summary>
public class ResourceScopeResolverTests
{
    private readonly Mock<IRepository> _repository = new();

    public ResourceScopeResolverTests()
    {
        Seed(new ProjectGroup { Id = 10 }, new ProjectGroup { Id = 20 });
        Seed(new Project { Id = 1, ProjectGroupId = 10 }, new Project { Id = 2, ProjectGroupId = 20 });
        Seed(new DeploymentEnvironment { Id = 100 }, new DeploymentEnvironment { Id = 200 });
        Seed(new Release { Id = 31, ProjectId = 1 }, new Release { Id = 32, ProjectId = 2 });
        Seed(new Channel { Id = 41, ProjectId = 1 });
        Seed(new DeploymentProcess { Id = 51, ProjectId = 1 });
        Seed(new DeploymentStep { Id = 61, ProcessId = 51 });
        Seed(new Deployment { Id = 71, ProjectId = 1, EnvironmentId = 100 }, new Deployment { Id = 72, ProjectId = 2, EnvironmentId = 200 });
        Seed(new ServerTask { Id = 81, ProjectId = 1, EnvironmentId = 100 }, new ServerTask { Id = 82, ProjectId = 0, EnvironmentId = 0 });
        Seed(new VariableSet { Id = 91, OwnerType = VariableSetOwnerType.Project, OwnerId = 1 }, new VariableSet { Id = 92, OwnerType = VariableSetOwnerType.LibraryVariableSet, OwnerId = 5 }, new VariableSet { Id = 93, OwnerType = VariableSetOwnerType.Environment, OwnerId = 200 });
        Seed(new Machine { Id = 101, EnvironmentIds = "[100,200]" }, new Machine { Id = 102, EnvironmentIds = "" });
        Seed(new DeploymentInterruption { Id = 111, DeploymentId = 72 });
        Seed(new Lifecycle { Id = 121, SpaceId = 2 });
        Seed(new DeploymentAccount { Id = 131, SpaceId = 2 });
        Seed(new Certificate { Id = 141, SpaceId = 2 });
        Seed(new ExternalFeed { Id = 151, SpaceId = 2 });
        Seed(new TargetTag { Id = 171, SpaceId = 2 });
        Seed(new Team { Id = 181, SpaceId = 2 }, new Team { Id = 182, SpaceId = 0 });
        Seed(new ScopedUserRole { Id = 191, TeamId = 182, SpaceId = 2 }, new ScopedUserRole { Id = 192, TeamId = 181, SpaceId = null }, new ScopedUserRole { Id = 193, TeamId = 182, SpaceId = null });
        Seed(new LibraryVariableSet { Id = 201, SpaceId = 2 });
    }

    // Kinds that only belong to a space: each found resource carries its space (none when shared by every space) and no placement.
    public static TheoryData<ResourceKind, int, int?> SpaceOnly => new()
    {
        { ResourceKind.Lifecycle, 121, 2 },
        { ResourceKind.DeploymentAccount, 131, 2 },
        { ResourceKind.Certificate, 141, 2 },
        { ResourceKind.ExternalFeed, 151, 2 },
        { ResourceKind.TargetTag, 171, 2 },
        { ResourceKind.Team, 181, 2 },
        { ResourceKind.Team, 182, null },
        { ResourceKind.ScopedUserRole, 191, null },
        { ResourceKind.ScopedUserRole, 192, 2 },
        { ResourceKind.ScopedUserRole, 193, null },
        { ResourceKind.LibraryVariableSet, 201, 2 }
    };

    [Theory]
    [MemberData(nameof(SpaceOnly))]
    public async Task SpaceOnlyKind_LocatesItsSpace_WithNoPlacement(ResourceKind kind, int id, int? expectedSpace)
    {
        var located = (await Registry().Get(kind).LocateAsync([id, 999], CancellationToken.None)).Single();

        located.ShouldBe(new LocatedResource(kind, id, expectedSpace, located.Targets));
        located.Targets.ShouldBeEmpty();
    }

    public static TheoryData<ResourceKind, int[], ResourceScopeTarget[]> Cases => new()
    {
        { ResourceKind.Project, [1, 2, 999], [new(1, 10), new(2, 20)] },
        { ResourceKind.ProjectGroup, [10, 999], [new(ProjectGroupId: 10)] },
        { ResourceKind.Environment, [200, 999], [new(EnvironmentId: 200)] },
        { ResourceKind.Release, [32, 999], [new(2, 20)] },
        { ResourceKind.Channel, [41], [new(1, 10)] },
        { ResourceKind.DeploymentProcess, [51], [new(1, 10)] },
        { ResourceKind.DeploymentStep, [61, 999], [new(1, 10)] },
        { ResourceKind.Deployment, [71, 72], [new(1, 10, 100), new(2, 20, 200)] },
        { ResourceKind.ServerTask, [81, 82], [new(1, 10, 100)] },
        { ResourceKind.VariableSet, [91, 92, 93], [new(1, 10), new(EnvironmentId: 200)] },
        { ResourceKind.Machine, [101, 102], [new(EnvironmentId: 100), new(EnvironmentId: 200)] },
        { ResourceKind.Interruption, [111, 999], [new(2, 20, 200)] }
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Resolves(ResourceKind kind, int[] ids, ResourceScopeTarget[] expected)
    {
        var targets = await Registry().Get(kind).ResolveAsync(ids, CancellationToken.None);

        targets.ShouldBe(expected, ignoreOrder: true);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task MissingIds_ResolveToNothing(ResourceKind kind)
    {
        (await Registry().Get(kind).ResolveAsync([999], CancellationToken.None)).ShouldBeEmpty();
    }

    public static TheoryData<ResourceKind> Kinds => new(Enum.GetValues<ResourceKind>());

    [Fact]
    public void EveryKind_HasExactlyOneResolver()
    {
        var kinds = ResolverTypes().Select(t => ((IResourceScopeResolver)Activator.CreateInstance(t, [null])).Kind).ToList();

        kinds.ShouldBe(Enum.GetValues<ResourceKind>(), ignoreOrder: true, customMessage: "each ResourceKind needs exactly one IResourceScopeResolver");
    }

    // A team of no space is a system team and an assignment of one is part of it; every other kind of no space is merely unbound.
    [Fact]
    public void OnlyTeamsAndTheirAssignments_AreSystemResourcesWhenSpaceless()
    {
        var registry = Registry();

        Enum.GetValues<ResourceKind>().Where(kind => registry.Get(kind).IsSystemWhenSpaceless).ShouldBe([ResourceKind.Team, ResourceKind.ScopedUserRole], ignoreOrder: true);
    }

    [Fact]
    public void Registry_UnknownKind_Throws()
    {
        var registry = new ResourceScopeResolverRegistry([]);

        Should.Throw<MissingResourceScopeResolverException>(() => registry.Get(ResourceKind.Project)).Kind.ShouldBe(ResourceKind.Project);
    }

    private static List<Type> ResolverTypes() => typeof(IResourceScopeResolver).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IResourceScopeResolver).IsAssignableFrom(t)).ToList();

    private ResourceScopeResolverRegistry Registry() => new(ResolverTypes().Select(t => (IResourceScopeResolver)Activator.CreateInstance(t, _repository.Object)));

    private void Seed<T>(params T[] rows) where T : class, IEntity
    {
        _repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<T, bool>>>())).Returns((Expression<Func<T, bool>> predicate) => (predicate == null ? rows.AsQueryable() : rows.AsQueryable().Where(predicate)).BuildMock());
    }
}
