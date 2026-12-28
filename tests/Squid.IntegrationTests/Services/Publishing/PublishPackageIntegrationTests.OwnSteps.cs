using System.Linq;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>What publishing does with the steps it made once a person changed them in Deploy, over the real schema.</summary>
public partial class PublishPackageIntegrationTests
{
    private const string PackageActionType = "Squid.TentaclePackage";

    [Fact]
    public async Task ANewVersion_AfterThePackageActionWasRenamed_IsSelectedForThatAction()
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, StaticSite("one"), "1.0.0");
        await PushAsync(space.SpaceId, StaticSite("two"), "1.0.1");

        var first = await PublishAsync(space, "1.0.0");
        await ChangeActionsAsync(first.ProjectId, PackageActionType, action => action.Name = "Fetch the site");
        var second = await PublishAsync(space, "1.0.1");

        second.ProcessUpdated.ShouldBeFalse();
        (await SelectedPackagesAsync(second.ReleaseId)).ShouldBe([("Fetch the site", "1.0.1")], "the deployment looks the version up by the name the step has");
    }

    private Task<List<(string Action, string Version)>> SelectedPackagesAsync(int releaseId) => QueryAsync(async r => (await r.QueryNoTracking<ReleaseSelectedPackage>(p => p.ReleaseId == releaseId).ToListAsync()).Select(p => (p.ActionName, p.Version)).ToList());

    private Task ChangeActionsAsync(int projectId, string actionType, Action<DeploymentAction> change) => Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        var processId = (await repository.QueryNoTracking<Project>(p => p.Id == projectId).SingleAsync()).DeploymentProcessId;
        var stepIds = await repository.QueryNoTracking<DeploymentStep>(s => s.ProcessId == processId).Select(s => s.Id).ToListAsync();

        foreach (var action in await repository.Query<DeploymentAction>(a => stepIds.Contains(a.StepId) && a.ActionType == actionType).ToListAsync()) change(action);

        await unitOfWork.SaveChangesAsync();
    });
}
