using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Process.Step;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Commands.Publishing;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Publishing;
using Xunit;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>An app never runs its package's PreDeploy and PostDeploy scripts: the first publish that leaves some out has to say so, and is refused with nothing written until it does.</summary>
public partial class PublishPackageIntegrationTests
{
    private const string RunPackageScripts = SpecialVariables.Action.PackageRunScripts;

    private static byte[] SiteWithScripts(string content = "<h1>hi</h1>") => Zip(("index.html", content), ("PreDeploy.sh", "echo pre"), ("postdeploy.ps1", "echo post"));

    [Fact]
    public async Task APackageWithScripts_IsRefusedOnce_AndNothingIsKept()
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, SiteWithScripts(), "1.0.0");
        await PushAsync(space.SpaceId, SiteWithScripts("two"), "1.0.1");

        var before = await CountsAsync();

        (await Should.ThrowAsync<PackageScriptsNotRunException>(() => PublishAsync(space, "1.0.0"))).Files.ShouldBe(["PreDeploy.sh", "postdeploy.ps1"]);
        (await Should.ThrowAsync<PackageScriptsNotRunException>(() => PreviewAsync(space, "1.0.0"))).Files.ShouldBe(["PreDeploy.sh", "postdeploy.ps1"]);
        (await CountsAsync()).ShouldBe(before);

        var first = await PublishWithoutScriptsAsync(space, "1.0.0");

        await AddHandPackageStepAsync((await ProjectAsync(first.ProjectId)).DeploymentProcessId);

        var second = await PublishAsync(space, "1.0.1");

        second.ProjectId.ShouldBe(first.ProjectId, "said once, the next version is not asked");
        second.ProcessUpdated.ShouldBeFalse();
        (await SaysInReleaseAsync(first.ReleaseId)).ShouldBe("False");
        (await SaysInReleaseAsync(second.ReleaseId)).ShouldBe("False");
    }

    // An app published by an earlier Squid runs the scripts. Its online release is not touched by the refusal, and deploys as it was made when it is published again.
    [Fact]
    public async Task AnAppWhoseStepRunsThem_IsAskedForItsNextVersion_NotForTheOneItHas()
    {
        var space = await SetUpAsync();
        var first = await PublishedBy1917Async(space);

        await PushAsync(space.SpaceId, SiteWithScripts("two"), "1.1.0");

        var before = await CountsAsync();

        await Should.ThrowAsync<PackageScriptsNotRunException>(() => PublishAsync(space, "1.1.0"));
        (await CountsAsync()).ShouldBe(before);
        (await PublishAsync(space, "1.0.0")).ReleaseId.ShouldBe(first.ReleaseId);

        var preview = await Run<IPublishService, PublishPreviewDto>(p => p.PreviewAsync(WithoutScripts(space, "1.1.0"), CancellationToken.None));

        preview.PackageScripts.RanBefore.ShouldBeTrue();
        preview.Process.ShouldBe(PublishProcessChange.Rebuild);

        var next = await PublishWithoutScriptsAsync(space, "1.1.0");

        next.ProcessUpdated.ShouldBeTrue();
        (await SaysInReleaseAsync(next.ReleaseId)).ShouldBe("False");
    }

    // Leaving the scripts out would mean making the steps again. Whoever agrees to that has not agreed to lose what a person changed, be it this one property.
    [Theory]
    [InlineData(false, null)]   // a person took the property out of the step
    [InlineData(false, "True")] // a person set it to True
    [InlineData(true, "True")]  // the same, and the recipe's plan changed since
    public async Task AStepAPersonSetToRunThem_IsAskedAboutAsAChangedStep(bool olderPlan, string says)
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, SiteWithScripts(), "1.0.0");
        await PushAsync(space.SpaceId, SiteWithScripts("two"), "1.0.1");

        var first = await PublishWithoutScriptsAsync(space, "1.0.0");

        await SetThePropertyAsync(first.ProjectId, olderPlan, says);

        var before = await CountsAsync();

        await Should.ThrowAsync<StepsChangedByHandException>(() => PublishAsync(space, "1.0.1"));
        await Should.ThrowAsync<StepsChangedByHandException>(() => PublishWithoutScriptsAsync(space, "1.0.1"));
        (await CountsAsync()).ShouldBe(before);
        (await PublishAsync(space, "1.0.0")).ReleaseId.ShouldBe(first.ReleaseId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AVersionStoredBeforeSquidNotedThem_IsReadAgain(bool hasScripts)
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, hasScripts ? SiteWithScripts() : StaticSite(), "1.0.0");
        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var package = await repository.Query<BuiltInPackage>(p => p.SpaceId == space.SpaceId).SingleAsync();
            var facts = PackageFactsJson.Deserialize(package.Facts);

            facts.Values.Remove(PackageFactKeys.PackageScripts).ShouldBeTrue();
            package.Facts = PackageFactsJson.Serialize(facts);

            await unitOfWork.SaveChangesAsync();
        });

        if (hasScripts) (await Should.ThrowAsync<PackageScriptsNotRunException>(() => PublishAsync(space, "1.0.0"))).Files.ShouldBe(["PreDeploy.sh", "postdeploy.ps1"]);
        else (await PublishAsync(space, "1.0.0")).ProjectCreated.ShouldBeTrue();
    }

    private static PublishPackageCommand WithoutScripts(Space space, string version) => new() { SpaceId = space.SpaceId, PackageId = PackageId, Version = version, EnvironmentId = space.EnvironmentId, TargetRoles = [Role], Inputs = new() { ["hostPort"] = "8080" }, WithoutPackageScripts = true };

    private Task<PublishPackageResponseData> PublishWithoutScriptsAsync(Space space, string version) => Run<IPublishService, PublishPackageResponseData>(p => p.PublishAsync(WithoutScripts(space, version), CancellationToken.None));

    // What the package step of the process the release was made with says: null when it says nothing, and the scripts run.
    private async Task<string> SaysInReleaseAsync(int releaseId)
    {
        var release = await QueryAsync(r => r.QueryNoTracking<Squid.Core.Persistence.Entities.Deployments.Release>(x => x.Id == releaseId).SingleAsync());
        var process = await Run<IDeploymentSnapshotService, Squid.Message.Models.Deployments.Snapshots.DeploymentProcessSnapshotDto>(s => s.LoadProcessSnapshotAsync(release.ProjectDeploymentProcessSnapshotId, CancellationToken.None));

        return process.Data.StepSnapshots.SelectMany(s => s.ActionSnapshots).First(a => a.ActionType == SpecialVariables.ActionTypes.TentaclePackage).Properties.GetValueOrDefault(RunPackageScripts);
    }

    // A package step of the person's own is theirs: what it runs is not what publishing asks about.
    private Task AddHandPackageStepAsync(int processId)
    {
        var action = new CreateOrUpdateDeploymentActionModel { Name = "Hand package", ActionType = SpecialVariables.ActionTypes.TentaclePackage, IsRequired = true, Properties = [new ActionPropertyModel { PropertyName = SpecialVariables.Action.PackageId, PropertyValue = PackageId }] };
        var step = new CreateOrUpdateDeploymentStepModel { Name = "Hand package", StepType = "Action", Condition = "Success", StartTrigger = "StartAfterPrevious", PackageRequirement = "LetSquidDecide", IsRequired = true, Properties = [new StepPropertyModel { PropertyName = SpecialVariables.Step.TargetRoles, PropertyValue = Role }], Actions = [action] };

        return Run<IDeploymentStepService, Squid.Message.Events.Deployments.Step.DeploymentStepCreatedEvent>(s => s.CreateDeploymentStepAsync(new CreateDeploymentStepCommand { SpaceId = 0, ProcessId = processId, Step = step }, CancellationToken.None));
    }

    private Task SetThePropertyAsync(int projectId, bool olderPlan, string says) => Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        var project = await repository.Query<Project>(p => p.Id == projectId).SingleAsync();
        var marker = PublishedProjectMarker.TryParse(project.Json);

        if (olderPlan) project.Json = project.Json.Replace(marker.PlanHash, "an-older-plan");

        foreach (var property in await repository.Query<DeploymentActionProperty>(p => p.PropertyName == RunPackageScripts).ToListAsync())
        {
            if (says == null) await repository.DeleteAsync(property);
            else property.PropertyValue = says;
        }

        await unitOfWork.SaveChangesAsync();
    });
}
