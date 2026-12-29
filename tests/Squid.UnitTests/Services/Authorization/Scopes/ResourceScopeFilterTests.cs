using System.Linq;
using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Exceptions;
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
    private readonly Mock<IRepository> _repository = new();
    private readonly ResourceScopeFilter _sut;

    private static readonly Project[] Projects = [new() { Id = 1, ProjectGroupId = 10 }, new() { Id = 2, ProjectGroupId = 20 }, new() { Id = 3, ProjectGroupId = 10 }];
    private static readonly ProjectGroup[] Groups = [new() { Id = 10 }, new() { Id = 20 }];
    private static readonly DeploymentEnvironment[] Environments = [new() { Id = 100 }, new() { Id = 200 }];
    private static readonly ServerTask[] Tasks = [new() { Id = 1, ProjectId = 1, EnvironmentId = 100 }, new() { Id = 2, ProjectId = 1, EnvironmentId = 200 }, new() { Id = 3, ProjectId = 0, EnvironmentId = 0 }];

    public ResourceScopeFilterTests()
    {
        _sut = new ResourceScopeFilter(_repository.Object, ProjectAccessMocks.Reader());

        Serve(Projects);
        Serve(Groups);
        Serve(Environments);
        Serve(Tasks);
        Serve<ProjectAccessSetting>([]);
    }

    private void Serve<T>(T[] rows) where T : class, IEntity => _repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<T, bool>>>())).Returns((Expression<Func<T, bool>> predicate) => (predicate == null ? rows.AsQueryable() : rows.AsQueryable().Where(predicate)).BuildMock());

    [Fact]
    public async Task OutsideAnyMessage_ReturnsTheQueryUntouched()
    {
        var query = Projects.AsQueryable();

        (await _sut.RestrictAsync(query, CancellationToken.None)).ShouldBeSameAs(query);
        (await _sut.FilterAsync(Projects, CancellationToken.None)).Count.ShouldBe(3);
        _repository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task UnrestrictedFrame_ReturnsTheQueryUntouched_WithoutLoadingScope()
    {
        _sut.Enter(this, ResourceScopeFrame.Unrestricted);
        var query = Projects.AsQueryable();

        (await _sut.RestrictAsync(query, CancellationToken.None)).ShouldBeSameAs(query);
        _repository.VerifyNoOtherCalls();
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
        var groups = await _sut.FilterAsync(Groups, CancellationToken.None);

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
        var result = await _sut.FilterAsync(Tasks, CancellationToken.None);

        result.Select(t => t.Id).ShouldBe(visible, ignoreOrder: true);
    }

    [Fact]
    public async Task Environments_NarrowToTheScopedOnes()
    {
        EnterScoped("1|-|100");

        var result = await _sut.FilterAsync(Environments, CancellationToken.None);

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
        _sut.Enter(this, Frame((Permission.ProjectView, [])));

        (await _sut.FilterAsync(Projects, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task OneRoleWithoutRestriction_ShowsEverything()
    {
        _sut.Enter(this, Frame((Permission.ProjectView, [Grant("1|-|-"), RoleScopeGrant.Unrestricted])));
        var query = Projects.AsQueryable();

        (await _sut.RestrictAsync(query, CancellationToken.None)).ShouldBeSameAs(query);
    }

    [Fact]
    public async Task SeveralRequiredPermissions_EachNarrows()
    {
        _sut.Enter(this, Frame((Permission.ProjectView, [Grant("1,2|-|-")]), (Permission.ReleaseView, [Grant("2,3|-|-")])));

        (await _sut.FilterAsync(Projects, CancellationToken.None)).Select(p => p.Id).ShouldBe([2]);
    }

    [Theory]
    [InlineData("-|-|100", 0)]   // nothing a project carries is restricted, so nothing is read
    [InlineData("1|-|-", 1)]     // one read of the given items through the same predicate the lists use
    public async Task FilteringLoadedItems_ReadsOnlyWhenTheScopeCanHideOne(string scope, int reads)
    {
        EnterScoped(scope);

        await _sut.FilterAsync(Projects, CancellationToken.None);

        _repository.Verify(r => r.QueryNoTracking(It.Is<Expression<Func<Project, bool>>>(predicate => predicate != null)), Times.Exactly(reads));
    }

    // ── Private and open projects ────────────────────────────────────────────────────────────────
    // Project 1 (group 10) is private and project 2 (group 20) is open to the space; project 3 (group 10) follows it.

    [Theory]
    [InlineData("-|-|-", false, new[] { 2, 3 })]         // a role on the whole space does not reach the private one
    [InlineData("-|10|-", false, new[] { 3 })]           // nor does a role on its group
    [InlineData("1|-|-", false, new[] { 1 })]            // a role on the project itself does
    [InlineData("1|10|-", false, new[] { 1, 3 })]
    [InlineData("-|-|-", true, new[] { 1, 2, 3 })]       // a space owner
    public async Task PrivateProject_IsListedOnlyForRolesOnIt_AndSpaceOwners(string scope, bool coversPrivate, int[] visible)
    {
        GivenPrivateAndOpenProjects();
        _sut.Enter(new object(), Frame((Permission.ProjectView, [Grant(scope) with { CoversPrivateProjects = coversPrivate }])));

        (await VisibleProjectsAsync()).ShouldBe(visible);
        (await _sut.FilterAsync(Projects, CancellationToken.None)).Select(p => p.Id).ShouldBe(visible, customMessage: "a list read from the database and one filtered after loading must agree");
    }

    [Fact]
    public async Task OpenProjects_ShowThemselvesAndTheirGroup_AndNothingUnbound()
    {
        GivenPrivateAndOpenProjects();
        _sut.Enter(new object(), Frame((Permission.ProjectView, [RoleScopeGrant.OpenProjects])));

        (await VisibleProjectsAsync()).ShouldBe([2]);
        (await _sut.FilterAsync(Groups, CancellationToken.None)).Select(g => g.Id).ShouldBe([20]);
        (await _sut.RestrictAsync(Tasks.AsQueryable(), CancellationToken.None)).ShouldBeEmpty("a member who holds no role sees open projects, not what belongs to no project");
    }

    // One open project must not lift what a role says about environments, nor show them to someone without a role.
    [Theory]
    [InlineData("-|-|100", new[] { 100 }, new[] { 1 })]
    [InlineData(null, new int[0], new int[0])]
    public async Task OpenProjects_SayNothingAboutEnvironments(string role, int[] environments, int[] machines)
    {
        GivenPrivateAndOpenProjects();
        _sut.Enter(new object(), Frame((Permission.ProjectView, role == null ? [RoleScopeGrant.OpenProjects] : [Grant(role), RoleScopeGrant.OpenProjects])));

        (await _sut.FilterAsync(Environments, CancellationToken.None)).Select(e => e.Id).ShouldBe(environments);
        (await _sut.FilterAsync(new[] { new Machine { Id = 1, EnvironmentIds = "[100]" }, new Machine { Id = 2, EnvironmentIds = "[200]" } }, CancellationToken.None)).Select(m => m.Id).ShouldBe(machines);
    }

    [Fact]
    public async Task GrantLimitedToProjects_ThatListsNone_SeesNoProject()
    {
        _sut.Enter(new object(), Frame((Permission.ProjectView, [Grant("-|-|-") with { LimitedToProjects = true }])));

        (await VisibleProjectsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task GrantsOnManyProjects_KeepTheirOwnEnvironments()
    {
        _sut.Enter(new object(), Frame((Permission.TaskView, [Grant("1|-|100"), Grant("3|-|100"), Grant("2|-|200")])));
        var tasks = new[] { new ServerTask { Id = 1, ProjectId = 1, EnvironmentId = 100 }, new ServerTask { Id = 2, ProjectId = 1, EnvironmentId = 200 }, new ServerTask { Id = 3, ProjectId = 3, EnvironmentId = 100 }, new ServerTask { Id = 4, ProjectId = 2, EnvironmentId = 200 }, new ServerTask { Id = 5, ProjectId = 2, EnvironmentId = 100 } };

        (await _sut.RestrictAsync(tasks.AsQueryable(), CancellationToken.None)).Select(t => t.Id).ShouldBe([1, 3, 4]);
    }

    // Projects 1 and 3 are in group 10, project 2 in group 20; 2 and 3 are private.
    [Fact]
    public async Task GrantsOnManyGroups_KeepWhetherTheyReachPrivateProjects()
    {
        Serve<ProjectAccessSetting>([new() { ProjectId = 2, Access = ProjectAccess.Private }, new() { ProjectId = 3, Access = ProjectAccess.Private }]);
        _sut.Enter(new object(), Frame((Permission.ProjectView, [Grant("-|20|-"), Grant("-|10|-") with { CoversPrivateProjects = false }])));

        (await VisibleProjectsAsync()).ShouldBe([1, 2]);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Guard_AnswersAPrivateProjectAsMissing(bool coversPrivate, bool refused)
    {
        var sut = new ResourceScopeFilter(_repository.Object, ProjectAccessMocks.Reader((1, 1, ProjectAccess.Private)));
        sut.Enter(new object(), Frame((Permission.ProcessEdit, [Grant("-|-|-") with { CoversPrivateProjects = coversPrivate }])));

        var ex = await Record.ExceptionAsync(() => sut.EnsureAsync([new ResourceScopeTarget(1, 10)], CancellationToken.None));

        (ex is PrivateProjectException).ShouldBe(refused);
    }

    // Projects 8 (private) and 9 (open) are deleted: their tasks are stored, and so are their settings.
    [Theory]
    [InlineData(true, new[] { 1, 8, 9, 0 })]
    [InlineData(false, new[] { 1, 9, 0 })]
    [InlineData(null, new[] { 9 })]
    public async Task WhatADeletedProjectLeft_IsListedByItsSetting(bool? reachesPrivateOrOnlyOpen, int[] projects)
    {
        Serve<ProjectAccessSetting>([new() { ProjectId = 8, Access = ProjectAccess.Private }, new() { ProjectId = 9, Access = ProjectAccess.Open }]);
        _sut.Enter(new object(), Frame((Permission.DeploymentView, [reachesPrivateOrOnlyOpen is { } reaches ? Grant("-|-|-") with { CoversPrivateProjects = reaches } : RoleScopeGrant.OpenProjects])));
        var tasks = new[] { 1, 8, 9, 0 }.Select(projectId => new ServerTask { Id = projectId + 1, ProjectId = projectId });

        (await _sut.RestrictAsync(tasks.AsQueryable(), CancellationToken.None)).Select(task => task.ProjectId).ShouldBe(projects);
    }

    private void GivenPrivateAndOpenProjects() => Serve<ProjectAccessSetting>([new() { ProjectId = 1, Access = ProjectAccess.Private }, new() { ProjectId = 2, Access = ProjectAccess.Open }]);

    private async Task<List<int>> VisibleProjectsAsync() => (await _sut.RestrictAsync(_repository.Object.QueryNoTracking<Project>(), CancellationToken.None)).Select(p => p.Id).ToList();

    [Fact]
    public async Task NestedMessage_NarrowsByItsOwnFrame_AndHandsBack()
    {
        var outer = new object();
        var inner = new object();

        _sut.Enter(outer, Frame((Permission.ProjectView, [Grant("1|-|-")])));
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

        _sut.Enter(outer, ResourceScopeFrame.Unrestricted);
        _sut.Enter(new object(), Frame((Permission.ProjectView, [Grant("1|-|-")])));
        _sut.Exit(outer);
        _sut.Exit(new object());

        (await _sut.FilterAsync(Projects, CancellationToken.None)).Count.ShouldBe(3);
    }

    [Fact]
    public async Task Guard_OutsideAMessage_OrForAnUnrestrictedFrame_DoesNothing()
    {
        await _sut.EnsureAsync([new ResourceScopeTarget(2, 20, 200)], CancellationToken.None);

        _sut.Enter(new object(), ResourceScopeFrame.Unrestricted);
        await _sut.EnsureAsync([new ResourceScopeTarget(2, 20, 200)], CancellationToken.None);

        _sut.Enter(new object(), Frame((Permission.ProjectView, [Grant("1|-|-"), RoleScopeGrant.Unrestricted])));
        await _sut.EnsureAsync([new ResourceScopeTarget(2, 20, 200)], CancellationToken.None);
    }

    [Theory]
    [InlineData(1, 10, 100, null)]
    [InlineData(3, 10, 100, null)]
    [InlineData(2, 20, 100, Permission.ProjectView)]
    [InlineData(1, 10, 200, Permission.ReleaseView)]
    public async Task Guard_RefusesTheFirstPermissionWhoseRolesDoNotCoverTheTarget(int projectId, int groupId, int environmentId, Permission? refused)
    {
        _sut.Enter(new object(), Frame((Permission.ProjectView, [Grant("-|10|-")]), (Permission.ReleaseView, [Grant("-|-|100")])));

        var ex = await Record.ExceptionAsync(() => _sut.EnsureAsync([new ResourceScopeTarget(projectId, groupId, environmentId)], CancellationToken.None));

        (ex as PermissionDeniedException)?.Permission.ShouldBe(refused.GetValueOrDefault());
        (ex == null).ShouldBe(refused == null);
    }

    // A target found mid-flow in another space than the one the message's permission was evaluated in is refused as not found, whatever
    // the scope; grants that hold in every space (no space), targets of no space (zero) and code running outside a message are not limited.
    [Theory]
    [InlineData(1, 1, "-|-|-", false)]
    [InlineData(1, 2, "-|-|-", true)]
    [InlineData(1, 2, "1|-|-", true)]
    [InlineData(null, 2, "-|-|-", false)]
    [InlineData(1, 0, "-|-|-", false)]
    public async Task SpaceGuard_RefusesATargetOfAnotherSpace(int? authorizedSpace, int targetSpace, string scope, bool refused)
    {
        _sut.Enter(new object(), new ResourceScopeFrame([new PermissionGrants(Permission.ProjectView, [Grant(scope)]) { SpaceId = authorizedSpace }]));

        var ex = await Record.ExceptionAsync(() => _sut.EnsureAsync(targetSpace, [new ResourceScopeTarget(1, 10)], CancellationToken.None));

        (ex is ResourceInUngrantedSpaceException).ShouldBe(refused, customMessage: ex?.Message);
        if (!refused) ex.ShouldBeNull();
    }

    [Fact]
    public async Task SpaceGuard_OutsideAMessage_DoesNothing()
    {
        await _sut.EnsureAsync(2, [new ResourceScopeTarget(1, 10)], CancellationToken.None);
    }

    private void EnterScoped(string scope) => _sut.Enter(new object(), Frame((Permission.ProjectView, [Grant(scope)])));

    private static ResourceScopeFrame Frame(params (Permission Permission, RoleScopeGrant[] Grants)[] permissions) => new(permissions.Select(p => new PermissionGrants(p.Permission, p.Grants)).ToList());

    private static RoleScopeGrant Grant(string scope)
    {
        var parts = scope.Split('|');

        return new RoleScopeGrant(Ids(parts[0]), Ids(parts[1]), Ids(parts[2])) { CoversPrivateProjects = true };
    }

    private static HashSet<int> Ids(string list) => list == "-" ? [] : list.Split(',').Select(int.Parse).ToHashSet();
}
