using System.Collections.Generic;
using System.Linq;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Publishing;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>Where the publisher owns their new app: exactly where they may deploy it, so that an empty list never turns into everywhere.</summary>
public class PublisherOwnershipTests
{
    private const int Caller = 42;

    private readonly Mock<ICurrentUser> _caller = new();
    private readonly Mock<IAuthorizationService> _authorization = new();
    private readonly Mock<IProjectDataProvider> _projects = new();
    private readonly Mock<IProjectRoleService> _roles = new();
    private readonly ProjectEntity _project = new() { Id = 7, SpaceId = 3, ProjectGroupId = 20 };
    private readonly List<List<int>> _givenIn = new();

    public PublisherOwnershipTests()
    {
        _caller.Setup(c => c.Id).Returns(Caller);
        _projects.Setup(p => p.GetProjectByIdAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(_project);
        _roles.Setup(r => r.MakeOwnerAsync(_project, Caller, It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).Callback<ProjectEntity, int, List<int>, CancellationToken>((_, _, environments, _) => _givenIn.Add(environments)).Returns(Task.CompletedTask);
    }

    [Fact]
    public async Task SeveralRoles_CountTogether_AndOneInEveryEnvironmentIsEnough()
    {
        MayDeploy(In(5, 8), In(8, 2));
        await GiveAsync();
        _givenIn.Single().ShouldBe([2, 5, 8]);

        MayDeploy(In(5), In());
        await GiveAsync();
        _givenIn.Last().ShouldBeNull("every environment");
    }

    [Fact]
    public async Task ARoleThatDoesNotReachTheProject_OpensNoEnvironment()
    {
        MayDeploy(In(5), In() with { ProjectIds = new HashSet<int> { 99 } }, In() with { ProjectGroupIds = new HashSet<int> { 21 } });
        await GiveAsync();
        _givenIn.Single().ShouldBe([5]);

        MayDeploy(In() with { ProjectIds = new HashSet<int> { 99 } });
        await GiveAsync();
        MayDeploy();
        await GiveAsync();
        _givenIn.Count.ShouldBe(1, "who may deploy it nowhere owns it nowhere");
    }

    [Theory]
    [InlineData(true, Caller)]
    [InlineData(false, null)]
    public async Task SquidItself_AndNobodyKnown_OwnNothing(bool isInternal, int? id)
    {
        MayDeploy(In());
        _caller.Setup(c => c.IsInternal).Returns(isInternal);
        _caller.Setup(c => c.Id).Returns(id);

        await GiveAsync();

        _givenIn.ShouldBeEmpty();
    }

    private Task GiveAsync() => new PublisherOwnership(_caller.Object, _authorization.Object, _projects.Object, _roles.Object).GiveAsync(7, CancellationToken.None);

    private void MayDeploy(params RoleScopeGrant[] grants) => _authorization.Setup(a => a.GetScopeGrantsAsync(It.Is<ResourceScopeRequest>(r => r.UserId == Caller && r.SpaceId == 3 && r.Permission == Permission.DeploymentCreate), It.IsAny<CancellationToken>())).ReturnsAsync(grants);

    private static RoleScopeGrant In(params int[] environmentIds) => RoleScopeGrant.Everything with { EnvironmentIds = environmentIds.ToHashSet() };
}
