using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Commands.Publishing;
using Squid.Message.Models.Publishing;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>
/// The publish preview over the real schema and services: what it describes is what publishing then does (the project and steps it creates, the release it creates
/// or reuses, the deployment's targets), it refuses what publishing refuses for the same reasons, and it writes no row of any kind.
/// </summary>
public partial class PublishPackageIntegrationTests
{
    private sealed record Counts(int Projects, int Steps, int Releases, int Deployments, int VariableSets, int Variables, int Tasks);

    [Fact]
    public async Task ThePreview_DescribesWhatPublishingThenCreates_AndWritesNothing()
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, StaticSite(), "1.0.0");

        var before = await CountsAsync();
        var preview = await PreviewAsync(space, "1.0.0", name: "Acme Site");

        (await CountsAsync()).ShouldBe(before, "a preview writes nothing");
        (preview.Project.IsNew, preview.Project.Name, preview.Process, preview.RecipeKind).ShouldBe((true, "Acme Site", PublishProcessChange.Create, "static-site"));
        preview.Steps.Select(s => (s.Name, s.ActionTypeName)).ShouldBe([("Deploy package", "Deploy a Package"), ("Serve site", "Run a Script")]);
        (preview.Release.IsNew, preview.Release.Version).ShouldBe((true, "1.0.0"));
        (preview.Deployment.EnvironmentName, preview.Deployment.Targets.Single()).ShouldBe(("Prod", "web-1"));
        preview.Inputs.ShouldBe(new Dictionary<string, string> { ["hostPort"] = "8080", ["healthPath"] = "" });

        var published = await PublishAsync(space, "1.0.0", name: "Acme Site");

        (await ProjectAsync(published.ProjectId)).Name.ShouldBe(preview.Project.Name);
        (await StepNamesAsync(published.ProjectId)).ShouldBe(preview.Steps.Select(s => s.Name).ToList());
    }

    [Fact]
    public async Task OnceAVersionIsPublished_ThePreviewUsesItsProjectAndRelease_AndANewVersionGetsANewRelease()
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, StaticSite("one"), "1.0.0");
        await PushAsync(space.SpaceId, StaticSite("two"), "1.0.1");

        var published = await PublishAsync(space, "1.0.0");
        var again = await PreviewAsync(space, "1.0.0");
        var next = await PreviewAsync(space, "1.0.1");

        (again.Project.Id, again.Project.IsNew, again.Process, again.Release.Id, again.Release.IsNew).ShouldBe((published.ProjectId, false, PublishProcessChange.Keep, published.ReleaseId, false));
        (next.Project.Id, next.Process, next.Release.Id, next.Release.IsNew).ShouldBe((published.ProjectId, PublishProcessChange.Keep, null, true));
    }

    // What the preview lists is what the process then is: a person's step, added by hand, is kept where it is and named as theirs.
    [Fact]
    public async Task ThePreview_ListsTheStepsAPersonAdded_AndTheProcessAfterPublishingIsThatList()
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, StaticSite("one"), "1.0.0");
        await PushAsync(space.SpaceId, StaticSite("two"), "1.0.1");

        var first = await PublishAsync(space, "1.0.0");

        await AddHandStepAsync((await ProjectAsync(first.ProjectId)).DeploymentProcessId, "Smoke test");

        var preview = await PreviewAsync(space, "1.0.1");
        var published = await PublishAsync(space, "1.0.1");

        preview.Steps.Select(s => (s.Name, s.Source)).ShouldBe([("Deploy package", PublishStepSource.Publishing), ("Serve site", PublishStepSource.Publishing), ("Smoke test", PublishStepSource.Person)]);
        preview.Steps[2].Properties["Squid.Action.Script.ScriptBody"].ShouldBe("(script, 1 lines)");
        (await StepNamesAsync(published.ProjectId)).ShouldBe(preview.Steps.Select(s => s.Name).ToList());
    }

    // Reusing the release of a version: the preview names the steps that release was saved with, and says its variables are taken again when a port changes.
    [Fact]
    public async Task ThePreviewOfAReusedRelease_NamesItsSavedSteps_AndSaysWhenItsVariablesAreRefreshed()
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, StaticSite(), "1.0.0");
        await PublishAsync(space, "1.0.0");

        var samePort = await PreviewAsync(space, "1.0.0");
        var newPort = await PreviewAsync(space, "1.0.0", port: 9090);

        samePort.Release.Steps.ShouldBe(["Deploy package", "Serve site"]);
        (samePort.Release.RefreshesVariables, newPort.Release.RefreshesVariables).ShouldBe((false, true));
    }

    [Fact]
    public async Task TheStateStamp_ChangesWhenATargetIsAddedForTheRoles_AndNotOtherwise()
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, StaticSite(), "1.0.0");

        var first = (await PreviewAsync(space, "1.0.0")).StateStamp;
        var again = (await PreviewAsync(space, "1.0.0")).StateStamp;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(new Machine { Name = "web-late", Slug = "web-late", Roles = Squid.Core.Services.DeploymentExecution.Filtering.DeploymentTargetFinder.SerializeRoles([Role]), EnvironmentIds = Squid.Core.Services.DeploymentExecution.Filtering.DeploymentTargetFinder.SerializeIds([space.EnvironmentId]), SpaceId = space.SpaceId, Endpoint = """{"CommunicationStyle":"TentaclePolling","SubscriptionId":"sub-late","Thumbprint":"IT-LATE"}""" });
            await unitOfWork.SaveChangesAsync();
        });

        var after = (await PreviewAsync(space, "1.0.0")).StateStamp;

        again.ShouldBe(first);
        after.ShouldNotBe(first);
    }

    public enum Refusal { LifecycleCannotDeployThere, EnvironmentOnlyInALaterPhase, RoleNoMachineHas, NameTaken, UnknownRecipe, BadPort }

    // Each refusal of a real publish, previewed first: the preview refuses with the same exception, and neither writes anything.
    [Theory]
    [InlineData(Refusal.LifecycleCannotDeployThere, typeof(DeploymentValidationException), typeof(PublishEnvironmentNotAllowedException))]
    [InlineData(Refusal.EnvironmentOnlyInALaterPhase, typeof(PublishDefaultsMissingException))]
    [InlineData(Refusal.RoleNoMachineHas, typeof(DeploymentValidationException))]
    [InlineData(Refusal.NameTaken, typeof(PublishProjectNameConflictException))]
    [InlineData(Refusal.UnknownRecipe, typeof(PublishRecipeUnknownException))]
    [InlineData(Refusal.BadPort, typeof(RecipeInputInvalidException))]
    public async Task ThePreview_RefusesWhatPublishingRefuses(Refusal refusal, Type expected, Type previewed = null)
    {
        var command = await RefusedCommandAsync(refusal);
        var before = await CountsAsync();

        (await Should.ThrowAsync<Exception>(() => Run<IPublishService, PublishPreviewDto>(p => p.PreviewAsync(command, CancellationToken.None)))).ShouldBeOfType(previewed ?? expected);
        (await Should.ThrowAsync<Exception>(() => Run<IPublishService, PublishPackageResponseData>(p => p.PublishAsync(command, CancellationToken.None)))).ShouldBeOfType(expected);
        (await CountsAsync()).ShouldBe(before);
    }

    private async Task<PublishPackageCommand> RefusedCommandAsync(Refusal refusal)
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, StaticSite(), "1.0.0");

        var command = new PublishPackageCommand { SpaceId = space.SpaceId, PackageId = PackageId, Version = "1.0.0", EnvironmentId = space.EnvironmentId, TargetRoles = [Role], Inputs = new() { ["hostPort"] = "8080" } };

        switch (refusal)
        {
            case Refusal.LifecycleCannotDeployThere: command.EnvironmentId = (await AddEnvironmentAsync(space, "Live", Placement.SecondPhase)).EnvironmentId; command.LifecycleId = await QueryAsync(r => r.QueryNoTracking<Lifecycle>().Select(l => l.Id).SingleAsync()); break;
            case Refusal.EnvironmentOnlyInALaterPhase: command.EnvironmentId = (await AddEnvironmentAsync(space, "Live", Placement.SecondPhase)).EnvironmentId; break;
            case Refusal.RoleNoMachineHas: command.TargetRoles = ["database"]; break;
            case Refusal.NameTaken: await AddProjectNamedAsync(space, PackageId); break;
            case Refusal.UnknownRecipe: command.RecipeKind = "kubernetes"; break;
            case Refusal.BadPort: command.Inputs["hostPort"] = "70000"; break;
        }

        return command;
    }

    private Task AddProjectNamedAsync(Space space, string name) => Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        await repository.InsertAsync(new Project { Name = name, Slug = name.ToLowerInvariant(), SpaceId = space.SpaceId, Json = string.Empty, IncludedLibraryVariableSetIds = "[]" });
        await unitOfWork.SaveChangesAsync();
    });

    private Task<PublishPreviewDto> PreviewAsync(Space space, string version, string name = null, int port = 8080)
    {
        var command = new PublishPackageCommand { SpaceId = space.SpaceId, PackageId = PackageId, Version = version, EnvironmentId = space.EnvironmentId, TargetRoles = [Role], Inputs = new() { ["hostPort"] = port.ToString() }, ProjectName = name };

        return Run<IPublishService, PublishPreviewDto>(publish => publish.PreviewAsync(command, CancellationToken.None));
    }

    private async Task<Counts> CountsAsync() => new(await CountAsync<Project>(), await CountAsync<DeploymentStep>(), await CountAsync<ReleaseEntity>(), await CountAsync<Deployment>(), await CountAsync<VariableSet>(), await CountAsync<Variable>(), await CountAsync<ServerTask>());
}
