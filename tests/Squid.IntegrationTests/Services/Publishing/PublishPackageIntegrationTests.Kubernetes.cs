using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Commands.Publishing;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Publishing;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>
/// A Dockerfile app on Kubernetes over the real schema: the recommendations read the environment's real targets and put the Kubernetes recipe first where only a
/// Kubernetes agent runs; publishing with it writes one containers step whose image is the environment's input, a release that selects no package, and a deployment.
/// </summary>
public partial class PublishPackageIntegrationTests
{
    private const string KubernetesRole = "k8s";
    private const string Image = "registry.example.com/acme/web:1.0.0";

    // An environment of its own whose only enabled target is a Kubernetes agent of the role (its Tentacle is disabled), in the space's first lifecycle phase.
    private async Task<Space> KubernetesEnvironmentAsync(Space space)
    {
        var kubernetes = await AddEnvironmentAsync(space, "Cluster");

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var tentacle = await repository.Query<Machine>(m => m.SpaceId == space.SpaceId && m.Name == "web-Cluster").SingleAsync();

            tentacle.IsDisabled = true;

            await repository.InsertAsync(new Machine { Name = "cluster-agent", Slug = "cluster-agent", Roles = DeploymentTargetFinder.SerializeRoles([KubernetesRole]), EnvironmentIds = DeploymentTargetFinder.SerializeIds([kubernetes.EnvironmentId]), SpaceId = space.SpaceId, Endpoint = """{"CommunicationStyle":"KubernetesAgent","SubscriptionId":"sub-k8s-it","Thumbprint":"IT-K8S","Namespace":"default"}""" });
            await unitOfWork.SaveChangesAsync();
        });

        return kubernetes;
    }

    private Task<PublishPackageResponseData> PublishToKubernetesAsync(Space space, string version, string image) => Run<IPublishService, PublishPackageResponseData>(publish => publish.PublishAsync(KubernetesCommand(space, version, image), CancellationToken.None));

    private static PublishPackageCommand KubernetesCommand(Space space, string version, string image) => new() { SpaceId = space.SpaceId, PackageId = PackageId, Version = version, RecipeKind = "kubernetes-containers", EnvironmentId = space.EnvironmentId, TargetRoles = [KubernetesRole], Inputs = new() { ["image"] = image } };

    [Fact]
    public async Task InAnEnvironmentWithOnlyAKubernetesAgent_TheKubernetesRecipeIsRecommendedFirst_AndTheDockerHostOneSaysWhyNot()
    {
        var space = await KubernetesEnvironmentAsync(await SetUpAsync());

        await PushAsync(space.SpaceId, DockerfileApp(), "1.0.0");

        var recommended = await Run<IRecipeRecommendationService, RecipeRecommendationsDto>(s => s.GetAsync(new GetRecipeRecommendationsRequest { SpaceId = space.SpaceId, PackageId = PackageId, Version = "1.0.0", EnvironmentId = space.EnvironmentId }, CancellationToken.None));
        var candidates = recommended.Selection.Candidates;

        candidates.Select(c => (c.Kind, c.RunsInEnvironment)).ShouldBe([("kubernetes-containers", (bool?)true), ("dockerfile", false)]);
        candidates[0].Inputs[0].ShouldSatisfyAllConditions(i => i.Name.ShouldBe("image"), i => i.Type.ShouldBe(PlanInputType.ContainerImage));
        candidates[1].EnvironmentMismatch.ShouldBe("The recipe runs on Ssh, TentacleListening, TentaclePolling targets, but environment 'Cluster' has only KubernetesAgent targets.", "the disabled Tentacle of the environment is not counted");
        recommended.EnvironmentTargetKinds.ShouldBe([ActionTargetKind.KubernetesAgent]);
    }

    [Fact]
    public async Task PublishingWithTheKubernetesRecipe_WritesAContainersStep_TheImageAsTheEnvironmentsInput_AndAReleaseWithNoPackage()
    {
        var space = await KubernetesEnvironmentAsync(await SetUpAsync());

        await PushAsync(space.SpaceId, DockerfileApp(), "1.0.0");

        var result = await PublishToKubernetesAsync(space, "1.0.0", Image);
        var project = await ProjectAsync(result.ProjectId);
        var step = (await StepsAsync(project.DeploymentProcessId)).Single();
        var action = await QueryAsync(r => r.QueryNoTracking<DeploymentAction>(a => a.StepId == step.Id).SingleAsync());
        var properties = await QueryAsync(r => r.QueryNoTracking<DeploymentActionProperty>(p => p.ActionId == action.Id).ToDictionaryAsync(p => p.PropertyName, p => p.PropertyValue));

        (result.RecipeKind, result.ProjectCreated, step.Name, action.ActionType).ShouldBe(("kubernetes-containers", true, "Deploy to Kubernetes", "Squid.KubernetesDeployContainers"));
        properties["Squid.Action.KubernetesContainers.Containers"].ShouldBe("""[{"Name":"squid-acme-web","Image":"#{Squid.Publish.Input.image | JsonEscape}","Ports":[{"key":"http","value":"8080","option":"TCP"}]}]""");
        properties["Squid.Action.KubernetesContainers.DeploymentName"].ShouldBe("squid-acme-web-p#{Squid.Project.Id}-e#{Squid.Environment.Id}");
        properties["Squid.Action.KubernetesContainers.ServicePorts"].ShouldBe("""[{"name":"http","port":"8080","targetPort":"8080","protocol":"TCP"}]""");
        (await InputVariablesAsync(project.Id)).ShouldBe([("Squid.Publish.Input.image", Image, space.EnvironmentId.ToString()), ("Squid.Publish.Input.namespace", "", space.EnvironmentId.ToString())], ignoreOrder: true);
        (await QueryAsync(r => r.QueryNoTracking<ReleaseSelectedPackage>(p => p.ReleaseId == result.ReleaseId).CountAsync())).ShouldBe(0, "the image is not a package the release selects");
        (await QueryAsync(r => r.QueryNoTracking<Deployment>(d => d.Id == result.DeploymentId).SingleAsync())).EnvironmentId.ShouldBe(space.EnvironmentId);
    }

    [Fact]
    public async Task ANewVersionWithANewImage_KeepsTheProcess_AndStoresTheNewImage()
    {
        var space = await KubernetesEnvironmentAsync(await SetUpAsync());

        await PushAsync(space.SpaceId, DockerfileApp("one"), "1.0.0");
        await PushAsync(space.SpaceId, DockerfileApp("two"), "1.0.1");

        var first = await PublishToKubernetesAsync(space, "1.0.0", Image);
        var stepsBefore = await StepsAsync((await ProjectAsync(first.ProjectId)).DeploymentProcessId);
        var second = await PublishToKubernetesAsync(space, "1.0.1", "registry.example.com/acme/web:1.0.1");

        second.ProcessUpdated.ShouldBeFalse("the image is the environment's input, not part of the process");
        (await StepsAsync((await ProjectAsync(first.ProjectId)).DeploymentProcessId)).Select(s => s.Id).ShouldBe(stepsBefore.Select(s => s.Id));
        (await InputVariablesAsync(first.ProjectId)).ShouldContain(("Squid.Publish.Input.image", "registry.example.com/acme/web:1.0.1", space.EnvironmentId.ToString()));
    }

    [Fact]
    public async Task ANamespaceGivenForTheEnvironment_IsKept_AndLeavingItOutLaterClearsIt()
    {
        var space = await KubernetesEnvironmentAsync(await SetUpAsync());

        await PushAsync(space.SpaceId, DockerfileApp("one"), "1.0.0");
        await PushAsync(space.SpaceId, DockerfileApp("two"), "1.0.1");

        var command = KubernetesCommand(space, "1.0.0", Image);

        command.Inputs["namespace"] = "team-a";

        var first = await Run<IPublishService, PublishPackageResponseData>(publish => publish.PublishAsync(command, CancellationToken.None));

        (await InputVariablesAsync(first.ProjectId)).ShouldContain(("Squid.Publish.Input.namespace", "team-a", space.EnvironmentId.ToString()));

        await PublishToKubernetesAsync(space, "1.0.1", Image);

        (await InputVariablesAsync(first.ProjectId)).ShouldContain(("Squid.Publish.Input.namespace", "", space.EnvironmentId.ToString()));
    }

    // A Docker host recipe on an environment whose only enabled target is a Kubernetes agent is refused before anything is written, naming the recipe that runs there.
    [Fact]
    public async Task TheDockerfileRecipe_OnlyKubernetesTargets_IsRefused_NamingTheKubernetesRecipe()
    {
        var space = await KubernetesEnvironmentAsync(await SetUpAsync());

        await PushAsync(space.SpaceId, DockerfileApp(), "1.0.0");

        var command = new PublishPackageCommand { SpaceId = space.SpaceId, PackageId = PackageId, Version = "1.0.0", EnvironmentId = space.EnvironmentId, TargetRoles = [KubernetesRole], Inputs = new() { ["hostPort"] = "8080" } };

        var refused = await Should.ThrowAsync<PublishRecipeTargetMismatchException>(() => Run<IPublishService, PublishPackageResponseData>(publish => publish.PublishAsync(command, CancellationToken.None)));
        var previewed = await Should.ThrowAsync<PublishRecipeTargetMismatchException>(() => Run<IPublishService, PublishPreviewDto>(publish => publish.PreviewAsync(command, CancellationToken.None)));

        (refused.RecipeKind, refused.AlternativeKind, previewed.AlternativeKind).ShouldBe(("dockerfile", "kubernetes-containers", "kubernetes-containers"));
        (await CountAsync<Project>()).ShouldBe(0);
    }

    [Fact]
    public async Task AnImageThatIsNoReference_IsRefused_AndNothingIsWritten()
    {
        var space = await KubernetesEnvironmentAsync(await SetUpAsync());

        await PushAsync(space.SpaceId, DockerfileApp(), "1.0.0");

        var ex = await Should.ThrowAsync<RecipeInputInvalidException>(() => PublishToKubernetesAsync(space, "1.0.0", "web:1\"}]"));

        ex.Input.ShouldBe("image");
        (await CountAsync<Project>()).ShouldBe(0);
    }
}
