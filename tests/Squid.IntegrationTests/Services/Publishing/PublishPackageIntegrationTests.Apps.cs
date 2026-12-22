using Microsoft.EntityFrameworkCore;
using Mediator.Net;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Message.Commands.Apps;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>Publishing by server only (<see cref="IAppPublishService"/>), through the same real services and schema.</summary>
public partial class PublishPackageIntegrationTests
{
    private Task<int> ServerIdAsync(Space space, string name = "web-1") => QueryAsync(r => r.QueryNoTracking<Machine>(m => m.SpaceId == space.SpaceId && m.Name == name).Select(m => m.Id).SingleAsync());

    private async Task<PublishAppResponseData> PublishAppAsync(PublishAppCommand command)
    {
        PublishAppResponseData data = null;

        await Run<IMediator>(async mediator => data = (await mediator.SendAsync<PublishAppCommand, PublishAppResponse>(command)).Data);

        return data;
    }

    [Fact]
    public async Task AnApp_GoesToTheChosenServerOnly_AndItsNextVersionToTheSameOne()
    {
        var space = await SetUpAsync();

        await AddSecondServerAsync(space);
        await PushAsync(space.SpaceId, StaticSite("one"), "1.0.0");
        await PushAsync(space.SpaceId, StaticSite("two"), "1.0.1");

        var serverId = await ServerIdAsync(space, "web-2");
        var first = await PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, Name = "My shop", MachineId = serverId, PackageId = PackageId, Version = "1.0.0", HealthPath = "/up" });
        var second = await PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, ProjectId = first.ProjectId, PackageId = PackageId, Version = "1.0.1" });

        first.EnvironmentId.ShouldBe(space.EnvironmentId);
        second.ProjectId.ShouldBe(first.ProjectId);
        (await ProjectAsync(first.ProjectId)).Name.ShouldBe("My shop");

        foreach (var deploymentId in new[] { first.DeploymentId, second.DeploymentId })
        {
            var deployment = await QueryAsync(r => r.QueryNoTracking<Deployment>(d => d.Id == deploymentId).SingleAsync());

            DeploymentTargetFinder.ParseTargetSelection(deployment.Json).SpecificMachineIds.ShouldBe([serverId], "web-1 has the same role and must be left alone");
        }

        (await InputVariablesAsync(first.ProjectId)).OrderBy(v => v.Name).Select(v => (v.Name, v.Value)).ShouldBe([("Squid.Publish.Input.healthPath", "/up"), ("Squid.Publish.Input.hostPort", "auto")], "the second version kept the first one's settings");
    }

    [Fact]
    public async Task ASpaceWithNothingButAServer_CanPublishItsFirstApp()
    {
        var space = await SetUpAsync();

        await RemoveDefaultsAsync(space);
        await PushAsync(space.SpaceId, StaticSite(), "1.0.0");

        var app = await PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, Name = "First", MachineId = await ServerIdAsync(space), PackageId = PackageId, Version = "1.0.0" });

        app.TaskId.ShouldBeGreaterThan(0);
        (await QueryAsync(r => r.QueryNoTracking<ProjectGroup>(g => g.SpaceId == space.SpaceId).CountAsync())).ShouldBe(1);
        (await QueryAsync(r => r.QueryNoTracking<Lifecycle>(l => l.SpaceId == space.SpaceId).CountAsync())).ShouldBe(1);
    }

    [Fact]
    public async Task APackageThatIsAnAppAlready_IsNotReplacedByANewAppOfTheSamePackage()
    {
        var space = await SetUpAsync();
        var serverId = await ServerIdAsync(space);

        await PushAsync(space.SpaceId, StaticSite(), "1.0.0");
        await PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, Name = "Shop", MachineId = serverId, PackageId = PackageId, Version = "1.0.0" });

        await Should.ThrowAsync<AppAlreadyExistsException>(() => PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, Name = "Another", MachineId = serverId, PackageId = PackageId, Version = "1.0.0" }));

        (await CountAsync<Deployment>()).ShouldBe(1);
    }

    private Task AddSecondServerAsync(Space space)
    {
        return Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(new Machine { Name = "web-2", Slug = "web-2", IsDisabled = false, Roles = DeploymentTargetFinder.SerializeRoles([Role]), EnvironmentIds = DeploymentTargetFinder.SerializeIds([space.EnvironmentId]), SpaceId = space.SpaceId, Endpoint = """{"CommunicationStyle":"TentaclePolling","SubscriptionId":"sub-it-b","Thumbprint":"IT-THUMBPRINT-B"}""" });
            await unitOfWork.SaveChangesAsync();
        });
    }

    private Task RemoveDefaultsAsync(Space space)
    {
        return Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var phaseIds = await (from p in repository.QueryNoTracking<LifecyclePhase>() join l in repository.QueryNoTracking<Lifecycle>(l => l.SpaceId == space.SpaceId) on p.LifecycleId equals l.Id select p.Id).ToListAsync();

            await repository.ExecuteDeleteAsync<LifecyclePhaseEnvironment>(e => phaseIds.Contains(e.PhaseId));
            await repository.ExecuteDeleteAsync<LifecyclePhase>(p => phaseIds.Contains(p.Id));
            await repository.ExecuteDeleteAsync<Lifecycle>(l => l.SpaceId == space.SpaceId);
            await repository.ExecuteDeleteAsync<ProjectGroup>(g => g.SpaceId == space.SpaceId);
            await unitOfWork.SaveChangesAsync();
        });
    }
}
