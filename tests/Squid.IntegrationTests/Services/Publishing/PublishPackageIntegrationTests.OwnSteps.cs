using System.Linq;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.OwnSteps;
using Squid.Message.Commands.Publishing;
using Squid.Message.Constants;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Apps;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.UnitTests.Services.Publishing.OwnSteps;
using Mediator.Net;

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

    // Only an action that will run, in a step of publishing, with the app's own package, gets the version.
    [Fact]
    public async Task TheVersion_IsSelectedForPublishingsOwnEnabledPackageActions_Only()
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, StaticSite("one"), "1.0.0");

        var projectId = (await PublishAsync(space, "1.0.0")).ProjectId;
        var processId = (await ProjectAsync(projectId)).DeploymentProcessId;

        await AddHandPackageStepAsync(processId);
        await ChangeStepsAsync(projectId, (repository, steps) => repository.InsertAllAsync(
        [
            new DeploymentAction { StepId = steps[0].Id, Name = "Off", ActionType = PackageActionType, ActionOrder = 2, IsDisabled = true },
            new DeploymentAction { StepId = steps[0].Id, Name = "Other", ActionType = PackageActionType, ActionOrder = 3 },
            new DeploymentAction { StepId = steps[0].Id, Name = "Second", ActionType = PackageActionType, ActionOrder = 4 }
        ]));
        await ChangeActionsAsync(projectId, PackageActionType, _ => { }, async (repository, actions) =>
        {
            foreach (var (name, package) in new[] { ("Off", PackageId), ("Other", "Other.App"), ("Second", PackageId.ToUpperInvariant()) })
                await repository.InsertAsync(new DeploymentActionProperty { ActionId = actions.Single(a => a.Name == name).Id, PropertyName = SpecialVariables.Action.PackageId, PropertyValue = package });
        });

        (await OwnedNamesAsync(processId)).ShouldBe(["Deploy package", "Second"]);

        await ChangeStepsAsync(projectId, (_, steps) => { steps[0].IsDisabled = true; return Task.CompletedTask; });
        (await OwnedNamesAsync(processId)).ShouldBeEmpty();
    }

    private Task<List<string>> OwnedNamesAsync(int processId) => Run<IPublishedProjectDataProvider, List<string>>(d => d.OwnedPackageActionNamesAsync(processId, PackageId, CancellationToken.None));

    // ── An app of a released Squid, whose steps this version has to make again ──────

    [Fact]
    public async Task AnAppOf1917ThatNobodyChanged_GetsItsNewSteps_WithoutAQuestion()
    {
        var space = await SetUpAsync();
        var first = await PublishedBy1917Async(space);

        (await StepsOfAsync(space, first.ProjectId)).ShouldSatisfyAllConditions(s => s.Changed.ShouldBeFalse(), s => s.Names.ShouldBe(["Deploy package", "Serve site"]), s => s.Sha256.ShouldBeNull());

        var second = await PublishAsync(space, "1.0.1");

        second.ProcessUpdated.ShouldBeTrue("or this proves nothing: the steps of this version are others than those of 1.9.17");
        (await ProcessAsync(first.ProjectId)).ShouldNotContain("echo mine");
        PublishedProjectMarker.TryParse((await ProjectAsync(first.ProjectId)).Json).StepsHash.ShouldNotBeNull();
        (await StepsOfAsync(space, first.ProjectId)).Changed.ShouldBeFalse();
    }

    [Fact]
    public async Task AnAppOf1917WithAChangedScript_IsAskedAbout_AndNothingIsWritten()
    {
        var space = await SetUpAsync();
        var first = await PublishedBy1917Async(space);

        await AddToTheScriptAsync(first.ProjectId);

        var before = (await CountsAsync(), await ProcessAsync(first.ProjectId), (await ProjectAsync(first.ProjectId)).Json);
        var publishing = await Should.ThrowAsync<StepsChangedByHandException>(() => PublishAsync(space, "1.0.1"));
        var previewing = await Should.ThrowAsync<StepsChangedByHandException>(() => PreviewAsync(space, "1.0.1"));

        publishing.Names.ShouldBe("Deploy package, Serve site");
        publishing.Steps.VersionWithThem.ShouldBeNull("the release of 1.0.0 has the steps from before the change");
        previewing.Message.ShouldBe(publishing.Message);
        (await CountsAsync(), await ProcessAsync(first.ProjectId), (await ProjectAsync(first.ProjectId)).Json).ShouldBe(before);

        (await StepsOfAsync(space, first.ProjectId)).ShouldSatisfyAllConditions(s => s.Changed.ShouldBeTrue(), s => s.Kept.ShouldBeFalse(), s => s.Sha256.ShouldBe(publishing.Steps.Sha256));
        (await PublishAsync(space, "1.0.0")).ReleaseId.ShouldBe(first.ReleaseId, "the version it has is no question");
    }

    [Fact]
    public async Task KeptSteps_GoWithEveryLaterVersion_UntilTheyAreAsMadeAgain()
    {
        var space = await SetUpAsync();
        var first = await PublishedBy1917Async(space);

        await AddToTheScriptAsync(first.ProjectId);

        var process = await ProcessAsync(first.ProjectId);
        var kept = await PublishAnsweringAsync(space, "1.0.1", c => c.Steps = PublishStepsAnswers.Keep);
        var later = await PublishAsync(space, "1.0.2");

        foreach (var published in new[] { kept, later })
        {
            published.ProcessUpdated.ShouldBeFalse();
            (await ScriptInReleaseAsync(published.ReleaseId)).ShouldEndWith("echo mine");
        }

        (await SelectedPackagesAsync(later.ReleaseId)).ShouldBe([("Deploy package", "1.0.2")]);
        (await ProcessAsync(first.ProjectId)).ShouldBe(process);
        (await StepsOfAsync(space, first.ProjectId)).ShouldSatisfyAllConditions(s => s.Changed.ShouldBeTrue(), s => s.Kept.ShouldBeTrue(), s => s.VersionWithThem.ShouldBe("1.0.2"));
        PublishedProjectMarker.TryParse((await ProjectAsync(first.ProjectId)).Json).PlanHash.ShouldBe(PublishedStepsSample.Read("static-site").Marker.PlanHash, "it still says what the steps were made from");
    }

    [Fact]
    public async Task KeptSteps_KeepTheirParts_AndOthersNeedNewSteps()
    {
        var space = await SetUpAsync();
        for (var i = 0; i < 4; i++) await PushAsync(space.SpaceId, DockerfileApp($"{i}"), $"1.0.{i}");
        var first = await PublishPartsAsync(space, "1.0.0", [Api, Worker]);
        await ShouldReadBackAsMadeAsync(first.ProjectId);
        await AddToTheScriptAsync(first.ProjectId);
        var process = await ProcessAsync(first.ProjectId);

        await PublishPartsAsync(space, "1.0.1", null, answer: c => c.Steps = PublishStepsAnswers.Keep);
        (await StoredPartsAsync(first.ProjectId)).ShouldBe([Api, Worker]);

        var before = (await CountsAsync(), (await ProjectAsync(first.ProjectId)).Json);
        (await Should.ThrowAsync<RecipeInputInvalidException>(() => PublishPartsAsync(space, "1.0.2", []))).Message.ShouldContain("changed by hand");
        (await CountsAsync(), (await ProjectAsync(first.ProjectId)).Json).ShouldBe(before);
        (await ProcessAsync(first.ProjectId)).ShouldBe(process);

        var shown = (await StepsOfAsync(space, first.ProjectId)).Sha256;
        (await PublishPartsAsync(space, "1.0.3", [], answer: c => (c.Steps, c.StepsSha256) = (PublishStepsAnswers.Replace, shown))).ProcessUpdated.ShouldBeTrue();
        (await StoredPartsAsync(first.ProjectId)).ShouldBeEmpty();
        (await StepsOfAsync(space, first.ProjectId)).Changed.ShouldBeFalse();
    }

    // Read from the database, the steps give both fingerprints their plan had, the one of today and the one 1.9.17 stored.
    private async Task ShouldReadBackAsMadeAsync(int projectId)
    {
        var project = await ProjectAsync(projectId);
        var marker = PublishedProjectMarker.TryParse(project.Json);
        var process = await Run<IDeploymentSnapshotService, DeploymentProcessSnapshotDataDto>(s => s.CaptureProjectProcessAsync(project.DeploymentProcessId, CancellationToken.None));
        var plan = OwnStepsReader.PlanOf(OwnStepsReader.Of(process));

        (DeploymentPlanFingerprint.Of(plan), DeploymentPlanFingerprint.WithoutRoles(plan)).ShouldBe((marker.PlanHash, marker.StepsHash));
        marker.Parts.ShouldNotBeEmpty();
    }

    // The word is written into the step that does not say, and nothing else in the steps is changed.
    [Theory]
    [InlineData(null, "False")]
    [InlineData("later", "False")]
    [InlineData("True", "True")]
    public async Task AgreeingToTheScripts_WritesOneWordIntoKeptSteps(string says, string after)
    {
        var space = await SetUpAsync();
        var first = await PublishedBy1917Async(space);

        await PushAsync(space.SpaceId, SiteWithScripts(), "1.0.3");
        await AddToTheScriptAsync(first.ProjectId);
        if (says != null) await ChangeActionsAsync(first.ProjectId, PackageActionType, _ => { }, (repository, actions) => repository.InsertAsync(new DeploymentActionProperty { ActionId = actions.Single().Id, PropertyName = RunPackageScripts, PropertyValue = says }));

        if (says != "True") await Should.ThrowAsync<PackageScriptsNotRunException>(() => PublishAnsweringAsync(space, "1.0.3", c => c.Steps = PublishStepsAnswers.Keep));

        var before = await ProcessAsync(first.ProjectId);
        var published = await PublishAnsweringAsync(space, "1.0.3", c => (c.Steps, c.WithoutPackageScripts) = (PublishStepsAnswers.Keep, true));

        (await SaysInReleaseAsync(published.ReleaseId)).ShouldBe(after);
        Without(await ProcessAsync(first.ProjectId)).ShouldBe(Without(before));

        static string Without(string process) => string.Join("\n", process.Split('\n').Where(l => !l.Contains(RunPackageScripts)));
    }

    // Another role for the whole app is taken over by the new steps, so nothing would be lost.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ARoleGivenInDeploy_IsAsked_OnlyWhenTheStepsHaveDifferentOnes(bool everyStep, bool asked)
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, StaticSite("one"), "1.0.0");
        await PushAsync(space.SpaceId, StaticSite("two"), "1.0.1");

        var first = await PublishAsync(space, "1.0.0");

        await ChangeStepsAsync(first.ProjectId, async (repository, steps) =>
        {
            var ids = steps.Take(everyStep ? 2 : 1).Select(s => s.Id).ToList();

            foreach (var roles in await repository.Query<DeploymentStepProperty>(p => ids.Contains(p.StepId) && p.PropertyName == SpecialVariables.Step.TargetRoles).ToListAsync()) roles.PropertyValue = "web,extra";
        });
        await SetThePropertyAsync(first.ProjectId, olderPlan: true, "False");

        if (asked) await Should.ThrowAsync<StepsChangedByHandException>(() => PublishAsync(space, "1.0.1"));
        else (await PublishAsync(space, "1.0.1")).ProcessUpdated.ShouldBeTrue();
    }

    // Two package actions in kept steps: only the one that does not say gets the word.
    [Fact]
    public async Task LeavingScriptsOut_ChangesNoActionThatSays()
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, StaticSite("one"), "1.0.0");

        var projectId = (await PublishAsync(space, "1.0.0")).ProjectId;
        var processId = (await ProjectAsync(projectId)).DeploymentProcessId;

        await ChangeStepsAsync(projectId, (repository, steps) => repository.InsertAsync(new DeploymentAction { StepId = steps[0].Id, Name = "Says yes", ActionType = PackageActionType, ActionOrder = 2 }));
        await ChangeActionsAsync(projectId, PackageActionType, _ => { }, async (repository, actions) =>
        {
            var ids = actions.Select(a => a.Id).ToList();

            foreach (var said in await repository.Query<DeploymentActionProperty>(p => ids.Contains(p.ActionId) && p.PropertyName == RunPackageScripts).ToListAsync()) said.PropertyValue = "later";

            await repository.InsertAsync(new DeploymentActionProperty { ActionId = actions.Single(a => a.Name == "Says yes").Id, PropertyName = RunPackageScripts, PropertyValue = "True" });
        });

        await Run<IPublishedProjectDataProvider>(d => d.LeavePackageScriptsOutAsync(processId, CancellationToken.None));

        (await Run<IPublishedProjectDataProvider, List<string>>(d => d.OwnedActionPropertyValuesAsync(processId, PackageActionType, RunPackageScripts, CancellationToken.None))).ShouldBe(["False", "True"], ignoreOrder: true);
    }

    // The app and its release as a 1.9.17 left them: its recorded steps and marker in the place of ours.
    private async Task<PublishPackageResponseData> PublishedBy1917Async(Space space)
    {
        foreach (var version in new[] { "1.0.0", "1.0.1", "1.0.2" }) await PushAsync(space.SpaceId, StaticSite(version), version);

        var first = await PublishAsync(space, "1.0.0");
        var recorded = PublishedStepsSample.Read("static-site");
        var feedId = (await QueryAsync(r => r.QueryNoTracking<ExternalFeed>(f => f.SpaceId == space.SpaceId).SingleAsync())).Id;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var project = await repository.Query<Project>(p => p.Id == first.ProjectId).SingleAsync();
            project.Json = recorded.ProjectJson;

            foreach (var old in await repository.Query<DeploymentStep>(s => s.ProcessId == project.DeploymentProcessId).ToListAsync()) await repository.DeleteAsync(old);
            await unitOfWork.SaveChangesAsync();

            foreach (var step in recorded.Steps) await AddRecordedStepAsync(repository, unitOfWork, project.DeploymentProcessId, feedId, step);
        });

        return first;
    }

    private static async Task AddRecordedStepAsync(IRepository repository, IUnitOfWork unitOfWork, int processId, int feedId, PublishedStepsSample.Step recorded)
    {
        var step = new DeploymentStep { ProcessId = processId, Name = recorded.Name, StepOrder = recorded.StepOrder, StepType = recorded.StepType, Condition = recorded.Condition, StartTrigger = recorded.StartTrigger, PackageRequirement = recorded.PackageRequirement, IsDisabled = recorded.IsDisabled, IsRequired = recorded.IsRequired };

        await repository.InsertAsync(step);
        await unitOfWork.SaveChangesAsync();
        await repository.InsertAllAsync(recorded.Properties.Select(p => new DeploymentStepProperty { StepId = step.Id, PropertyName = p.Key, PropertyValue = p.Value }).ToList());

        foreach (var a in recorded.Actions)
        {
            var action = new DeploymentAction { StepId = step.Id, Name = a.Name, ActionType = a.ActionType, ActionOrder = a.ActionOrder, IsDisabled = a.IsDisabled, IsRequired = a.IsRequired, WorkerPoolId = a.WorkerPoolId, CanBeUsedForProjectVersioning = a.CanBeUsedForProjectVersioning };

            await repository.InsertAsync(action);
            await unitOfWork.SaveChangesAsync();
            await repository.InsertAllAsync(a.Properties.Select(p => new DeploymentActionProperty { ActionId = action.Id, PropertyName = p.Key, PropertyValue = p.Key == SpecialVariables.Action.PackageFeedId ? $"{feedId}" : p.Value }).ToList());
        }

        await unitOfWork.SaveChangesAsync();
    }

    private Task AddToTheScriptAsync(int projectId) => ChangeActionsAsync(projectId, "Squid.Script", _ => { }, async (repository, actions) =>
    {
        var id = actions.Single().Id;

        (await repository.Query<DeploymentActionProperty>(p => p.ActionId == id && p.PropertyName == SpecialVariables.Action.ScriptBody).SingleAsync()).PropertyValue += "\necho mine";
    });

    private Task<PublishPackageResponseData> PublishAnsweringAsync(Space space, string version, Action<PublishPackageCommand> answer)
    {
        var command = WithoutScripts(space, version);
        command.WithoutPackageScripts = false;
        answer(command);

        return Run<IPublishService, PublishPackageResponseData>(p => p.PublishAsync(command, CancellationToken.None));
    }

    private async Task<AppStepsDto> StepsOfAsync(Space space, int projectId)
    {
        AppStepsDto steps = null;

        await Run<IMediator>(async mediator => steps = (await mediator.RequestAsync<GetAppStepsRequest, GetAppStepsResponse>(new GetAppStepsRequest { SpaceId = space.SpaceId, ProjectId = projectId })).Data);

        return steps;
    }

    private async Task<string> ScriptInReleaseAsync(int releaseId)
    {
        var release = await QueryAsync(r => r.QueryNoTracking<Squid.Core.Persistence.Entities.Deployments.Release>(x => x.Id == releaseId).SingleAsync());
        var process = await Run<IDeploymentSnapshotService, Squid.Message.Models.Deployments.Snapshots.DeploymentProcessSnapshotDto>(s => s.LoadProcessSnapshotAsync(release.ProjectDeploymentProcessSnapshotId, CancellationToken.None));

        return process.Data.StepSnapshots[1].ActionSnapshots.Single().Properties[SpecialVariables.Action.ScriptBody];
    }

    // Everything in the process, a line for each property.
    private async Task<string> ProcessAsync(int projectId)
    {
        var processId = (await ProjectAsync(projectId)).DeploymentProcessId;
        var process = await Run<IDeploymentSnapshotService, Squid.Message.Models.Deployments.Snapshots.DeploymentProcessSnapshotDataDto>(s => s.CaptureProjectProcessAsync(processId, CancellationToken.None));

        return string.Join("\n", process.StepSnapshots.SelectMany(s => s.Properties.Select(p => $"{s.Id} {s.Name} {p.Key} {p.Value}").Order(StringComparer.Ordinal).Concat(s.ActionSnapshots.SelectMany(a => a.Properties.Select(p => $"{a.Id} {a.Name} {p.Key} {p.Value}").Order(StringComparer.Ordinal)))));
    }

    private Task ChangeStepsAsync(int projectId, Func<IRepository, List<DeploymentStep>, Task> change) => Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        var processId = (await repository.QueryNoTracking<Project>(p => p.Id == projectId).SingleAsync()).DeploymentProcessId;

        await change(repository, await repository.Query<DeploymentStep>(s => s.ProcessId == processId).OrderBy(s => s.StepOrder).ToListAsync());
        await unitOfWork.SaveChangesAsync();
    });

    private Task<List<(string Action, string Version)>> SelectedPackagesAsync(int releaseId) => QueryAsync(async r => (await r.QueryNoTracking<ReleaseSelectedPackage>(p => p.ReleaseId == releaseId).ToListAsync()).Select(p => (p.ActionName, p.Version)).ToList());

    private Task ChangeActionsAsync(int projectId, string actionType, Action<DeploymentAction> change, Func<IRepository, List<DeploymentAction>, Task> also = null) => Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        var processId = (await repository.QueryNoTracking<Project>(p => p.Id == projectId).SingleAsync()).DeploymentProcessId;
        var stepIds = await repository.QueryNoTracking<DeploymentStep>(s => s.ProcessId == processId).Select(s => s.Id).ToListAsync();

        var actions = await repository.Query<DeploymentAction>(a => stepIds.Contains(a.StepId) && a.ActionType == actionType).ToListAsync();

        actions.ForEach(change);
        if (also != null) await also(repository, actions);

        await unitOfWork.SaveChangesAsync();
    });
}
