using System.Linq;
using System.Linq.Expressions;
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
/// A message naming a project that is gone, through the authorization stage with the real target resolver, resolvers, space cache and
/// authorization service over an in-memory world. Deleting a project removes nothing but the project, so what it left says where it was. The
/// message names space 1; project 1 still exists there, in group 10, and project 9 is deleted.
/// </summary>
public class DeletedProjectAuthorizationTests
{
    public enum Leftover { Process, VariableSet, Channel, Release, Deployment }

    public enum Caller { SpaceOne, SpaceTwo, BothSpaces, Administrator }

    public enum Limit { Nothing, OtherProject, TheProject, ProjectGroup, Environment }

    public enum Outcome { Authorized, NotFound, Denied }

    private readonly Mock<IRepository> _repository = new();
    private readonly Mock<ITeamDataProvider> _teams = new();
    private readonly Mock<IScopedUserRoleDataProvider> _scopedRoles = new();
    private readonly Mock<IUserRoleDataProvider> _roles = new();
    private readonly ResourceSpaceCache _spaces = new(new ResourceSpaceCacheSetting());

    public DeletedProjectAuthorizationTests()
    {
        Seed(new Project { Id = 1, SpaceId = 1, ProjectGroupId = 10 });
        Leave();

        _teams.Setup(t => t.GetTeamIdsByUserIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync([5]);
        _roles.Setup(r => r.GetPermissionsAsync(50, It.IsAny<CancellationToken>())).ReturnsAsync([nameof(Permission.ProjectView)]);
        _roles.Setup(r => r.GetPermissionsAsync(60, It.IsAny<CancellationToken>())).ReturnsAsync([nameof(Permission.AdministerSystem)]);
        _scopedRoles.ServeRolesWithScopes();
    }

    public static TheoryData<Leftover, Caller, Outcome> Leftovers()
    {
        var data = new TheoryData<Leftover, Caller, Outcome>();

        foreach (var left in Enum.GetValues<Leftover>())
        {
            data.Add(left, Caller.SpaceOne, Outcome.NotFound);
            data.Add(left, Caller.SpaceTwo, Outcome.Denied);
            data.Add(left, Caller.BothSpaces, Outcome.Authorized);
            data.Add(left, Caller.Administrator, Outcome.Authorized);
        }

        return data;
    }

    // Any one of the records it left in space 2 is enough: a person may since have deleted the others.
    [Theory]
    [MemberData(nameof(Leftovers))]
    public async Task WhatIsLeft_PlacesTheProjectInItsSpace(Leftover left, Caller caller, Outcome expected)
    {
        Leave((left, 2));
        Arrange(caller);

        (await OutcomeAsync(9)).ShouldBe(expected);
    }

    // As for any id that matches nothing: the message is decided in the space it names, and its handler answers.
    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task NothingLeftInASpace_IsLeftToTheHandler(int? storedSpace)
    {
        if (storedSpace is { } space) Leave((Leftover.Process, space));

        Arrange(Caller.SpaceOne);

        (await OutcomeAsync(9)).ShouldBe(Outcome.Authorized);
    }

    // Sent twice: what was found must not be remembered as one of the two spaces.
    [Theory]
    [InlineData(Caller.SpaceOne, Outcome.NotFound)]
    [InlineData(Caller.BothSpaces, Outcome.NotFound)]
    [InlineData(Caller.Administrator, Outcome.Authorized)]
    public async Task RecordsLeftInTwoSpaces_AreRefusedEveryTime(Caller caller, Outcome expected)
    {
        Leave((Leftover.Process, 2), (Leftover.Channel, 1));
        Arrange(caller);

        (await OutcomeAsync(9)).ShouldBe(expected);
        (await OutcomeAsync(9)).ShouldBe(expected);
    }

    [Fact]
    public async Task ADeletedProjectOfAnotherSpace_NextToALiveOne_IsRefused()
    {
        Leave((Leftover.Process, 2));
        Arrange(Caller.SpaceOne);

        (await OutcomeAsync(1)).ShouldBe(Outcome.Authorized);
        (await OutcomeAsync(1, 9)).ShouldBe(Outcome.NotFound);
    }

    // Inside its own space it stays the project it was; its group is not known any more, so a role limited to groups does not cover it.
    [Theory]
    [InlineData(Limit.Nothing, Outcome.Authorized)]
    [InlineData(Limit.OtherProject, Outcome.Denied)]
    [InlineData(Limit.TheProject, Outcome.Authorized)]
    [InlineData(Limit.ProjectGroup, Outcome.Denied)]
    [InlineData(Limit.Environment, Outcome.Authorized)]
    public async Task InItsOwnSpace_ARoleReachesNoFurtherThanItsScope(Limit limit, Outcome expected)
    {
        Leave((Leftover.Process, 1));
        Arrange(Caller.SpaceOne, limit);

        (await OutcomeAsync(9)).ShouldBe(expected);
    }

    // Every project of a message is held to the role: one that exists by its own row, a deleted one by what it left, a missing one by nothing.
    [Theory]
    [InlineData(Limit.TheProject, 9, Outcome.Denied)]
    [InlineData(Limit.OtherProject, 9, Outcome.Denied)]
    [InlineData(Limit.OtherProject, 404, Outcome.Authorized)]
    [InlineData(Limit.ProjectGroup, 404, Outcome.Authorized)]
    public async Task NamedNextToALiveProject_EachIsHeldToTheRole(Limit limit, int other, Outcome expected)
    {
        Leave((Leftover.Process, 1));
        Arrange(Caller.SpaceOne, limit);

        (await OutcomeAsync(1, other)).ShouldBe(expected);
    }

    [Fact]
    public async Task AProjectThatExists_IsNotLookedForAmongWhatIsLeft()
    {
        Arrange(Caller.SpaceOne, Limit.OtherProject);

        (await OutcomeAsync(1)).ShouldBe(Outcome.Authorized);

        _repository.Verify(r => r.QueryNoTracking(It.IsAny<Expression<Func<DeploymentProcess, bool>>>()), Times.Never);
    }

    private void Leave(params (Leftover Kind, int SpaceId)[] left)
    {
        Seed(Of(left, Leftover.Process, space => new DeploymentProcess { ProjectId = 9, SpaceId = space }).Append(new DeploymentProcess { ProjectId = 1, SpaceId = 1 }).ToArray());
        Seed(Of(left, Leftover.VariableSet, space => new VariableSet { OwnerType = VariableSetOwnerType.Project, OwnerId = 9, SpaceId = space }).Append(new VariableSet { OwnerType = VariableSetOwnerType.Environment, OwnerId = 9, SpaceId = 3 }).ToArray());
        Seed(Of(left, Leftover.Channel, space => new Channel { ProjectId = 9, SpaceId = space }));
        Seed(Of(left, Leftover.Release, space => new Release { ProjectId = 9, SpaceId = space }));
        Seed(Of(left, Leftover.Deployment, space => new Deployment { ProjectId = 9, SpaceId = space }));
    }

    private static T[] Of<T>((Leftover Kind, int SpaceId)[] left, Leftover kind, Func<int, T> create) => left.Where(l => l.Kind == kind).Select(l => create(l.SpaceId)).ToArray();

    private void Arrange(Caller caller, Limit limit = Limit.Nothing)
    {
        var roles = caller switch
        {
            Caller.SpaceOne => [Role(50, 1)],
            Caller.SpaceTwo => [Role(50, 2)],
            Caller.BothSpaces => [Role(50, 1), Role(50, 2)],
            _ => new List<ScopedUserRole> { Role(60, null) }
        };

        _scopedRoles.Setup(s => s.GetByTeamIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(roles);
        _scopedRoles.Setup(s => s.GetProjectScopeAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(limit switch { Limit.OtherProject => [1], Limit.TheProject => [9], _ => [] });
        _scopedRoles.Setup(s => s.GetProjectGroupScopeAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(limit == Limit.ProjectGroup ? [10] : []);
        _scopedRoles.Setup(s => s.GetEnvironmentScopeAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(limit == Limit.Environment ? [100] : []);
    }

    private static ScopedUserRole Role(int userRoleId, int? spaceId) => new() { Id = 100 + userRoleId + (spaceId ?? 0), TeamId = 5, UserRoleId = userRoleId, SpaceId = spaceId };

    private async Task<Outcome> OutcomeAsync(params int[] projectIds)
    {
        var message = new ProjectsMessage { ProjectIds = projectIds.ToList() };
        var resolvers = typeof(IResourceScopeResolver).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IResourceScopeResolver).IsAssignableFrom(t)).Select(t => (IResourceScopeResolver)Activator.CreateInstance(t, _repository.Object));
        var targets = new MessageScopeTargetResolver(new ResourceScopeResolverRegistry(resolvers), _spaces);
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

    [RequiresPermission(Permission.ProjectView)]
    private class ProjectsMessage : ICommand, ISpaceScoped
    {
        public int? SpaceId { get; set; } = 1;

        [ResourceScope(ResourceKind.Project)] public List<int> ProjectIds { get; set; }
    }
}
