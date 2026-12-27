using Shouldly;
using Squid.Core.Services.Publishing.Recipes.Build;
using Squid.Message.Models.Publishing;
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
    public void TheWorkflowPullsEveryImageTheTestsUse()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);

        while (folder != null && !File.Exists(Path.Combine(folder.FullName, "Squid.sln"))) folder = folder.Parent;

        var builds = from node in Enum.GetValues<NodeRelease>() from manager in Enum.GetValues<BuildPackageManager>() from kind in Enum.GetValues<BuildKind>() select BuildDockerfile.Images(new BuildChoices { Node = node, PackageManager = manager, Kind = kind });
        var pulled = File.ReadLines(Path.Combine(folder!.FullName, ".github", "workflows", "e2e-publish-docker.yml")).Single(l => l.Trim().StartsWith("IMAGES: ", StringComparison.Ordinal)).Trim()["IMAGES: ".Length..].Split(' ');

        pulled.ShouldBe(builds.SelectMany(i => i).Append("busybox:latest").Distinct(), ignoreOrder: true);
    }
}
