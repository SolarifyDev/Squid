using System.Linq;
using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.UnitTests.Services.Authorization.Scopes;

/// <summary>
/// List narrowing. World: project 1 in group 10, project 2 in group 20, project 3 in group 10; environments 100 and 200. The caller's
/// role scope for the message's permission is given per test as "projects|groups|environments" ("-" = unrestricted).
/// </summary>
public class ResourceScopeFilterTests
{
    private readonly Mock<IAuthorizationService> _authorization = new();
    private readonly Mock<IRepository> _repository = new();
    private readonly ResourceScopeFilter _sut;

    private static readonly Project[] Projects = [new() { Id = 1, ProjectGroupId = 10 }, new() { Id = 2, ProjectGroupId = 20 }, new() { Id = 3, ProjectGroupId = 10 }];

    public ResourceScopeFilterTests()
    {
        _sut = new ResourceScopeFilter(_authorization.Object, _repository.Object);

        _repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<Project, bool>>>())).Returns((Expression<Func<Project, bool>> predicate) => Projects.AsQueryable().Where(predicate).BuildMock());
    }

    [Fact]
    public async Task OutsideAnyMessage_ReturnsTheQueryUntouched()
    {
        var query = Projects.AsQueryable();

        (await _sut.RestrictAsync(query, CancellationToken.None)).ShouldBeSameAs(query);
        (await _sut.FilterAsync(Projects, CancellationToken.None)).Count.ShouldBe(3);
        _authorization.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task UnrestrictedFrame_ReturnsTheQueryUntouched_WithoutLoadingScope()
    {
        _sut.Enter(this, ResourceScopeFrame.Unrestricted);
        var query = Projects.AsQueryable();

        (await _sut.RestrictAsync(query, CancellationToken.None)).ShouldBeSameAs(query);
        _authorization.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("-|-|-")]
    [InlineData("-|-|100")]
    public async Task ScopeThatRestrictsNothingTheEntityCarries_ReturnsTheQueryUntouched(string scope)
    {
        EnterScoped(scope);
        var query = Projects.AsQueryable();

        (await _sut.RestrictAsync(query, CancellationToken.None)).ShouldBeSameAs(query, customMessage: "an unrestricted caller's SQL must be exactly what it was");
        (await _sut.RestrictsAsync<Project>(CancellationToken.None)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("1|-|-", new[] { 1 }, new[] { 10 })]
    [InlineData("-|10|-", new[] { 1, 3 }, new[] { 10 })]
    [InlineData("2|10|-", new[] { 1, 2, 3 }, new[] { 10, 20 })]
    [InlineData("9|-|-", new int[0], new int[0])]
    public async Task ProjectDimension_NarrowsProjectsAndTheirGroups(string scope, int[] visibleProjects, int[] visibleGroups)
    {
        EnterScoped(scope);

        var projects = (await _sut.RestrictAsync(Projects.AsQueryable(), CancellationToken.None)).Select(p => p.Id).ToList();
        var groups = await _sut.FilterAsync([new ProjectGroup { Id = 10 }, new ProjectGroup { Id = 20 }], CancellationToken.None);

        projects.ShouldBe(visibleProjects, ignoreOrder: true);
        groups.Select(g => g.Id).ShouldBe(visibleGroups, ignoreOrder: true);
    }

    [Theory]
    [InlineData("-|-|100", new[] { 1, 3 })]
    [InlineData("1|-|200", new[] { 2, 3 })]
    [InlineData("-|10|100", new[] { 1, 3 })]
    public async Task Deployments_NarrowByProjectAndEnvironment_AndUnboundTasksStayVisible(string scope, int[] visible)
    {
        EnterScoped(scope);
        var tasks = new[] { new ServerTask { Id = 1, ProjectId = 1, EnvironmentId = 100 }, new ServerTask { Id = 2, ProjectId = 1, EnvironmentId = 200 }, new ServerTask { Id = 3, ProjectId = 0, EnvironmentId = 0 } };

        var result = await _sut.FilterAsync(tasks, CancellationToken.None);

        result.Select(t => t.Id).ShouldBe(visible, ignoreOrder: true);
    }

    [Fact]
    public async Task Environments_NarrowToTheScopedOnes()
    {
        EnterScoped("1|-|100");

        var result = await _sut.FilterAsync([new DeploymentEnvironment { Id = 100 }, new DeploymentEnvironment { Id = 200 }], CancellationToken.None);

        result.Select(e => e.Id).ShouldBe([100]);
    }

    [Fact]
    public async Task Machines_AreVisibleOnlyWhenEveryEnvironmentIsInScope()
    {
        EnterScoped("-|-|100");
        var machines = new[] { new Machine { Id = 1, EnvironmentIds = "[100]" }, new Machine { Id = 2, EnvironmentIds = "[100,200]" }, new Machine { Id = 3, EnvironmentIds = "" } };

        var result = await _sut.FilterAsync(machines, CancellationToken.None);

        result.Select(m => m.Id).ShouldBe([1, 3]);
        (await _sut.RestrictsAsync<Machine>(CancellationToken.None)).ShouldBeTrue();
    }

    [Fact]
    public async Task NoGrantingRole_SeesNothing()
    {
        _authorization.Setup(a => a.GetScopeGrantsAsync(It.IsAny<ResourceScopeRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _sut.Enter(this, new ResourceScopeFrame(1, [Permission.ProjectView], 1));

        (await _sut.FilterAsync(Projects, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task OneRoleWithoutRestriction_ShowsEverything()
    {
        _authorization.Setup(a => a.GetScopeGrantsAsync(It.IsAny<ResourceScopeRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync([Grant("1|-|-"), RoleScopeGrant.Unrestricted]);
        _sut.Enter(this, new ResourceScopeFrame(1, [Permission.ProjectView], 1));
        var query = Projects.AsQueryable();

        (await _sut.RestrictAsync(query, CancellationToken.None)).ShouldBeSameAs(query);
    }

    [Fact]
    public async Task SeveralRequiredPermissions_EachNarrows()
    {
        _authorization.Setup(a => a.GetScopeGrantsAsync(It.Is<ResourceScopeRequest>(r => r.Permission == Permission.ProjectView), It.IsAny<CancellationToken>())).ReturnsAsync([Grant("1,2|-|-")]);
        _authorization.Setup(a => a.GetScopeGrantsAsync(It.Is<ResourceScopeRequest>(r => r.Permission == Permission.ReleaseView), It.IsAny<CancellationToken>())).ReturnsAsync([Grant("2,3|-|-")]);
        _sut.Enter(this, new ResourceScopeFrame(1, [Permission.ProjectView, Permission.ReleaseView], 1));

        (await _sut.FilterAsync(Projects, CancellationToken.None)).Select(p => p.Id).ShouldBe([2]);
    }

    [Fact]
    public async Task Scope_IsLoadedOncePerMessage_ForTheCallerPermissionAndSpace()
    {
        EnterScoped("1|-|-");

        await _sut.FilterAsync(Projects, CancellationToken.None);
        await _sut.RestrictAsync(Projects.AsQueryable(), CancellationToken.None);

        _authorization.Verify(a => a.GetScopeGrantsAsync(It.Is<ResourceScopeRequest>(r => r.UserId == 7 && r.Permission == Permission.ProjectView && r.SpaceId == 1), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task NestedMessage_NarrowsByItsOwnFrame_AndHandsBack()
    {
        var outer = new object();
        var inner = new object();
        _authorization.Setup(a => a.GetScopeGrantsAsync(It.IsAny<ResourceScopeRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync([Grant("1|-|-")]);

        _sut.Enter(outer, new ResourceScopeFrame(7, [Permission.ProjectView], 1));
        _sut.Enter(inner, ResourceScopeFrame.Unrestricted);
        (await _sut.FilterAsync(Projects, CancellationToken.None)).Count.ShouldBe(3);

        _sut.Exit(inner);
        (await _sut.FilterAsync(Projects, CancellationToken.None)).Select(p => p.Id).ShouldBe([1]);

        _sut.Exit(outer);
        (await _sut.FilterAsync(Projects, CancellationToken.None)).Count.ShouldBe(3);
    }

    [Fact]
    public async Task ExitingAnOuterMessage_AlsoDropsAFrameAFailedInnerMessageLeft()
    {
        var outer = new object();
        _authorization.Setup(a => a.GetScopeGrantsAsync(It.IsAny<ResourceScopeRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync([Grant("1|-|-")]);

        _sut.Enter(outer, ResourceScopeFrame.Unrestricted);
        _sut.Enter(new object(), new ResourceScopeFrame(7, [Permission.ProjectView], 1));
        _sut.Exit(outer);
        _sut.Exit(new object());

        (await _sut.FilterAsync(Projects, CancellationToken.None)).Count.ShouldBe(3);
    }

    private void EnterScoped(string scope)
    {
        _authorization.Setup(a => a.GetScopeGrantsAsync(It.IsAny<ResourceScopeRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync([Grant(scope)]);
        _sut.Enter(this, new ResourceScopeFrame(7, [Permission.ProjectView], 1));
    }

    private static RoleScopeGrant Grant(string scope)
    {
        var parts = scope.Split('|');

        return new RoleScopeGrant(Ids(parts[0]), Ids(parts[1]), Ids(parts[2]));
    }

    private static HashSet<int> Ids(string list) => list == "-" ? [] : list.Split(',').Select(int.Parse).ToHashSet();
}
