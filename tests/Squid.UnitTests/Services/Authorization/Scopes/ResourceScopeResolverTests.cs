using System.Linq;
using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.UnitTests.Services.Authorization.Scopes;

/// <summary>
/// Every resolver against one in-memory world: groups 10/20, project 1 in group 10 and project 2 in group 20, environments 100/200, and what
/// project 9 of space 2 left when it was deleted. The same resolvers run against Postgres in the integration tier; this tier pins what each
/// kind resolves to and that missing ids resolve to nothing.
/// </summary>
public class ResourceScopeResolverTests
{
    private readonly Mock<IRepository> _repository = new();

    public ResourceScopeResolverTests()
    {
        Seed(new ProjectGroup { Id = 10 }, new ProjectGroup { Id = 20 });
        Seed(new Project { Id = 1, ProjectGroupId = 10 }, new Project { Id = 2, ProjectGroupId = 20, SpaceId = 2 });
        Seed(new DeploymentEnvironment { Id = 100 }, new DeploymentEnvironment { Id = 200 });
        Seed(new Release { Id = 31, ProjectId = 1 }, new Release { Id = 32, ProjectId = 2 }, new Release { Id = 39, ProjectId = 9, SpaceId = 2 });
        Seed(new Channel { Id = 41, ProjectId = 1 }, new Channel { Id = 49, ProjectId = 9, SpaceId = 2 });
        Seed(new DeploymentProcess { Id = 51, ProjectId = 1 }, new DeploymentProcess { Id = 59, ProjectId = 9, SpaceId = 2 });
        Seed(new DeploymentStep { Id = 61, ProcessId = 51 }, new DeploymentStep { Id = 69, ProcessId = 59 });
        Seed(new DeploymentAction { Id = 66, StepId = 61 }, new DeploymentAction { Id = 68, StepId = 69 });
        Seed(new Deployment { Id = 71, ProjectId = 1, EnvironmentId = 100 }, new Deployment { Id = 72, ProjectId = 2, EnvironmentId = 200 }, new Deployment { Id = 79, ProjectId = 9, EnvironmentId = 200, SpaceId = 2 });
        Seed(new ServerTask { Id = 81, ProjectId = 1, EnvironmentId = 100 }, new ServerTask { Id = 82, ProjectId = 0, EnvironmentId = 0 }, new ServerTask { Id = 89, ProjectId = 9, EnvironmentId = 200, SpaceId = 2 });
        Seed(new VariableSet { Id = 91, OwnerType = VariableSetOwnerType.Project, OwnerId = 1 }, new VariableSet { Id = 92, OwnerType = VariableSetOwnerType.LibraryVariableSet, OwnerId = 5 }, new VariableSet { Id = 93, OwnerType = VariableSetOwnerType.Environment, OwnerId = 200 }, new VariableSet { Id = 94, OwnerType = VariableSetOwnerType.Runbook, OwnerId = 221, SpaceId = 2 }, new VariableSet { Id = 99, OwnerType = VariableSetOwnerType.Project, OwnerId = 9, SpaceId = 2 });
        Seed(new Machine { Id = 101, EnvironmentIds = "[100,200]" }, new Machine { Id = 102, EnvironmentIds = "" });
        Seed(new DeploymentInterruption { Id = 111, DeploymentId = 72 }, new DeploymentInterruption { Id = 119, DeploymentId = 79, SpaceId = 2 });
        Seed(new Lifecycle { Id = 121, SpaceId = 2 });
        Seed(new DeploymentAccount { Id = 131, SpaceId = 2 });
        Seed(new Certificate { Id = 141, SpaceId = 2 });
        Seed(new ExternalFeed { Id = 151, SpaceId = 2 });
        Seed(new MachinePolicy { Id = 161, SpaceId = 2 }, new MachinePolicy { Id = 162, SpaceId = 1, IsDefault = true }, new MachinePolicy { Id = 163, SpaceId = 0 });
        Seed(new TargetTag { Id = 171, SpaceId = 2 });
        Seed(new Team { Id = 181, SpaceId = 2 }, new Team { Id = 182, SpaceId = 0 }, new Team { Id = 183, SpaceId = 0 }, new Team { Id = 184, SpaceId = 0 }, new Team { Id = 185, SpaceId = 0 });
        Seed(new ScopedUserRole { Id = 191, TeamId = 182, SpaceId = 2 }, new ScopedUserRole { Id = 192, TeamId = 181, SpaceId = null }, new ScopedUserRole { Id = 193, TeamId = 182, SpaceId = null }, new ScopedUserRole { Id = 194, TeamId = 183, SpaceId = 2 }, new ScopedUserRole { Id = 195, TeamId = 184, SpaceId = null });
        Seed(new Space { Id = 2, OwnerTeamId = 183 }, new Space { Id = 3, OwnerTeamId = 184 }, new Space { Id = 4, OwnerTeamId = 185 }, new Space { Id = 5, OwnerTeamId = 185 }, new Space { Id = 6 });
        Seed(new LibraryVariableSet { Id = 201, SpaceId = 2 });
        Seed(new RunbookRun { Id = 211, ProjectId = 2, EnvironmentId = 200, SpaceId = 2 },
            new RunbookRun { Id = 212, ProjectId = 2, EnvironmentId = 100, SpaceId = 1 });
        Seed(new Runbook { Id = 221, ProjectId = 2, SpaceId = 2 },
            new Runbook { Id = 222, ProjectId = 2, SpaceId = 1 });
        Seed(new AppSetupRun { Id = 231, ProjectId = 2, SpaceId = 2 }, new AppSetupRun { Id = 232, SpaceId = 2 }, new AppSetupRun { Id = 239, ProjectId = 9, SpaceId = 2 });
    }

    // Kinds that only belong to a space: each found resource carries its space (none when shared by every space) and no placement. A team of
    // no space is placed in the one space it owns while it holds no system-level role (183, and its assignment 194); a system team (182, owner
    // of nothing), an owners team holding a system-level role (184) and a team owning two spaces (185) are shared by every space. The
    // placement of a team of no space is never fixed.
    public static TheoryData<ResourceKind, int, int?, bool> SpaceOnly => new()
    {
        { ResourceKind.Lifecycle, 121, 2, true },
        { ResourceKind.DeploymentAccount, 131, 2, true },
        { ResourceKind.Certificate, 141, 2, true },
        { ResourceKind.ExternalFeed, 151, 2, true },
        { ResourceKind.MachinePolicy, 161, 2, true },
        { ResourceKind.MachinePolicy, 162, 1, true },
        { ResourceKind.MachinePolicy, 163, null, false },
        { ResourceKind.TargetTag, 171, 2, true },
        { ResourceKind.Team, 181, 2, true },
        { ResourceKind.Team, 182, null, false },
        { ResourceKind.Team, 183, 2, false },
        { ResourceKind.Team, 184, null, false },
        { ResourceKind.Team, 185, null, false },
        { ResourceKind.ScopedUserRole, 191, null, false },
        { ResourceKind.ScopedUserRole, 192, 2, true },
        { ResourceKind.ScopedUserRole, 193, null, false },
        { ResourceKind.ScopedUserRole, 194, 2, false },
        { ResourceKind.ScopedUserRole, 195, null, false },
        { ResourceKind.LibraryVariableSet, 201, 2, true }
    };

    [Theory]
    [MemberData(nameof(SpaceOnly))]
    public async Task SpaceOnlyKind_LocatesItsSpace_WithNoPlacement(ResourceKind kind, int id, int? expectedSpace, bool expectedFixed)
    {
        var located = (await Registry().Get(kind).LocateAsync([id, 999], CancellationToken.None)).Single();

        located.ShouldBe(new LocatedResource(kind, id, expectedSpace, located.Targets) { SpaceIsFixed = expectedFixed });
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
        { ResourceKind.DeploymentAction, [66, 999], [new(1, 10)] },
        { ResourceKind.Deployment, [71, 72], [new(1, 10, 100), new(2, 20, 200)] },
        { ResourceKind.ServerTask, [81, 82], [new(1, 10, 100)] },
        { ResourceKind.VariableSet, [91, 92, 93, 94], [new(1, 10), new(EnvironmentId: 200)] },
        { ResourceKind.Machine, [101, 102], [new(EnvironmentId: 100), new(EnvironmentId: 200)] },
        { ResourceKind.Interruption, [111, 999], [new(2, 20, 200)] },
        // A historical run keeps its stored placement without inheriting a project group from another space.
        { ResourceKind.RunbookRun, [211, 212, 999], [new(2, 20, 200), new(ProjectId: 2, EnvironmentId: 100)] },
        { ResourceKind.Runbook, [221, 222, 999], [new(2, 20), new(ProjectId: 2)] },
        // The second one has no app yet, so it is only in its space.
        { ResourceKind.AppSetup, [231, 232, 999], [new(2, 20)] }
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Resolves(ResourceKind kind, int[] ids, ResourceScopeTarget[] expected)
    {
        var targets = await Registry().Get(kind).ResolveAsync(ids, CancellationToken.None);

        targets.ShouldBe(expected, ignoreOrder: true);
    }

    [Fact]
    public async Task VariableSetScopeResolver_ExcludesRunbookOwnedVariableSets()
    {
        var resolver = Registry().Get(ResourceKind.VariableSet);

        (await resolver.LocateAsync([94], CancellationToken.None)).ShouldBeEmpty();
        (await resolver.ResolveAsync([94], CancellationToken.None)).ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task MissingIds_ResolveToNothing(ResourceKind kind)
    {
        (await Registry().Get(kind).ResolveAsync([999], CancellationToken.None)).ShouldBeEmpty();
    }

    // A deleted project's group is not known any more, so a role limited to groups does not cover what it left.
    [Theory]
    [InlineData(ResourceKind.Release, 39, null)]
    [InlineData(ResourceKind.Channel, 49, null)]
    [InlineData(ResourceKind.DeploymentProcess, 59, null)]
    [InlineData(ResourceKind.DeploymentStep, 69, null)]
    [InlineData(ResourceKind.DeploymentAction, 68, null)]
    [InlineData(ResourceKind.Deployment, 79, 200)]
    [InlineData(ResourceKind.ServerTask, 89, 200)]
    [InlineData(ResourceKind.VariableSet, 99, null)]
    [InlineData(ResourceKind.Interruption, 119, 200)]
    [InlineData(ResourceKind.AppSetup, 239, null)]
    public async Task WhatADeletedProjectLeft_StaysInItsSpaceAndProject(ResourceKind kind, int id, int? expectedEnvironment)
    {
        var located = (await Registry().Get(kind).LocateAsync([id], CancellationToken.None)).Single();

        located.SpaceId.ShouldBe(2);
        located.SpaceIsFixed.ShouldBeTrue();
        located.Targets.ShouldBe([new ResourceScopeTarget(ProjectId: 9, EnvironmentId: expectedEnvironment)]);
    }

    // Everything that asks whether a project exists (a reference to it, a plan preview) keeps being told that it does not.
    [Fact]
    public async Task ADeletedProject_IsNotFound()
    {
        (await Registry().Get(ResourceKind.Project).LocateAsync([9], CancellationToken.None)).ShouldBeEmpty();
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
