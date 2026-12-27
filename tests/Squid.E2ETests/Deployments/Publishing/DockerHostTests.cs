using Shouldly;
using Squid.Core.Services.Publishing.Recipes.StaticSite;
using Xunit;

namespace Squid.E2ETests.Deployments.Publishing;

[Trait("Category", "PublishRecipeDockerE2E")]
public class DockerHostTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void ADockerThatAnswersIsUsed_AndAMissingOneSkipsWhereItIsNotRequired(bool answers, bool isRequired) => DockerHost.IsUsable(answers, isRequired).ShouldBe(answers);

    [Fact]
    public void AMissingDockerFails_WhereItIsRequired() => Should.Throw<InvalidOperationException>(() => DockerHost.IsUsable(answers: false, isRequired: true)).Message.ShouldContain("docker info");

    [Fact]
    public void TheWorkflowPullsTheImageThatStaticSitesAreServedWith()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);

        while (folder != null && !File.Exists(Path.Combine(folder.FullName, "Squid.sln"))) folder = folder.Parent;

        File.ReadAllText(Path.Combine(folder!.FullName, ".github", "workflows", "e2e-publish-docker.yml")).ShouldContain($"IMAGES: busybox:latest {StaticSiteRecipe.ServerImage}\n");
    }
}
