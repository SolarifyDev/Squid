using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>
/// A recipe that runs on none of the target kinds the publish deploys to is refused by the preview and the publish before anything is written, naming a recipe
/// that fits the package and runs there. Targets of no known kind, and environments with no target of the roles, are left to the checks that came before.
/// </summary>
public partial class PublishServiceTests
{
    private static Machine Target(int id, string style) => new() { Id = id, Name = $"t-{id}", SpaceId = SpaceId, Endpoint = $$"""{"CommunicationStyle":"{{style}}"}""" };

    [Fact]
    public async Task ADockerHostRecipe_OnlyKubernetesTargets_IsRefused_NamingTheKubernetesRecipe_AndNothingIsWritten()
    {
        StoredPackage(StaticAndDockerfile());
        _targets = [Target(1, "KubernetesAgent"), Target(2, "KubernetesApi")];

        var published = await Should.ThrowAsync<PublishRecipeTargetMismatchException>(() => Service().PublishAsync(Command(), CancellationToken.None));

        _applications.ShouldBeEmpty();
        _deploymentCommands.ShouldBeEmpty();
        PreviewsAsANewProject();

        var previewed = await Should.ThrowAsync<PublishRecipeTargetMismatchException>(() => Service().PreviewAsync(Command(), CancellationToken.None));

        (published.RecipeKind, published.AlternativeKind).ShouldBe(("dockerfile", "kubernetes-containers"));
        published.FoundTargetKinds.ShouldBe([ActionTargetKind.KubernetesApi, ActionTargetKind.KubernetesAgent]);
        published.Message.ShouldBe("The recipe 'dockerfile' runs on Ssh, TentacleListening, TentaclePolling targets, but the enabled targets this publish deploys to in environment 5 are KubernetesApi, KubernetesAgent. The recipe 'kubernetes-containers' runs there: publish with recipeKind 'kubernetes-containers'.");
        previewed.Message.ShouldBe(published.Message);
    }

    [Fact]
    public async Task WhenNoRecipeThatFitsRunsThere_TheRefusalSaysSo()
    {
        StoredPackage(StaticOnly());
        _targets = [Target(1, "KubernetesAgent")];

        var refused = await Should.ThrowAsync<PublishRecipeTargetMismatchException>(() => Service().PublishAsync(Command(), CancellationToken.None));

        refused.AlternativeKind.ShouldBeNull();
        refused.Message.ShouldEndWith("No recipe that fits this package runs on them: publish to targets of a kind the recipe runs on.");
    }

    [Theory]
    [InlineData("TentaclePolling", "KubernetesAgent")]
    [InlineData(null, null)]
    public async Task OneTargetOfAKindTheRecipeRunsOn_OrNoKnownKind_PublishesAsBefore(string first, string second)
    {
        StoredPackage(StaticAndDockerfile());
        _targets = [new Machine { Id = 1, Name = "a", SpaceId = SpaceId, Endpoint = first == null ? null : $$"""{"CommunicationStyle":"{{first}}"}""" }, new Machine { Id = 2, Name = "b", SpaceId = SpaceId, Endpoint = second == null ? null : $$"""{"CommunicationStyle":"{{second}}"}""" }];

        (await Service().PublishAsync(Command(), CancellationToken.None)).RecipeKind.ShouldBe("dockerfile");
    }

    [Fact]
    public async Task TheKubernetesRecipe_OnKubernetesTargets_IsNotRefused()
    {
        StoredPackage(StaticAndDockerfile());
        _targets = [Target(1, "KubernetesAgent")];

        var command = Command("kubernetes-containers");

        command.Inputs = new() { [PlanInputNames.Image] = "registry.example.com/acme/web:1.2.3" };

        (await Service().PublishAsync(command, CancellationToken.None)).RecipeKind.ShouldBe("kubernetes-containers");
        _applications.Single().InputValues.ShouldBe(new Dictionary<string, string> { ["image"] = "registry.example.com/acme/web:1.2.3", ["namespace"] = "" }, ignoreOrder: true);
    }
}
