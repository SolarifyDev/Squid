using Shouldly;
using Squid.Core.Services.Publishing.Recipes.Build;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.Node;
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
        var builds = from node in Enum.GetValues<NodeRelease>() from manager in Enum.GetValues<BuildPackageManager>() from kind in Enum.GetValues<BuildKind>() select BuildDockerfile.Images(new BuildChoices { Node = node, PackageManager = manager, Kind = kind });
        var pulled = LinesOfTheWorkflow().Single(l => l.Trim().StartsWith("IMAGES: ", StringComparison.Ordinal)).Trim()["IMAGES: ".Length..].Split(' ');

        pulled.ShouldBe(builds.SelectMany(i => i).Append("busybox:latest").Distinct(), ignoreOrder: true);
    }

    // One condition and its opposite: whatever is added later runs in one of the two jobs, and in no more than one.
    [Fact]
    public void TheWorkflowRunsEveryTestInOneOfItsTwoJobs()
    {
        const string named = ".PublishRecipeParts";
        var lines = LinesOfTheWorkflow().Select(l => l.Trim()).ToList();
        var classes = GetType().Assembly.GetTypes().Where(t => t.GetCustomAttributesData().Any(a => a.AttributeType == typeof(TraitAttribute) && "PublishRecipeDockerE2E".Equals(a.ConstructorArguments[1].Value))).ToList();

        lines.Where(l => l.StartsWith("is: ", StringComparison.Ordinal)).ShouldBe(["is: '~'", "is: '!~'"]);
        lines.Single(l => l.Contains("--filter")).ShouldContain($"--filter \"Category=PublishRecipeDockerE2E&FullyQualifiedName${{{{ matrix.is }}}}{named}\" ");
        classes.Select(c => c.FullName!.Contains(named)).Distinct().Count().ShouldBe(2, "both jobs have tests; a job whose filter finds none is green and says nothing");
    }

    private static IEnumerable<string> LinesOfTheWorkflow()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);

        while (folder != null && !File.Exists(Path.Combine(folder.FullName, "Squid.sln"))) folder = folder.Parent;

        return File.ReadLines(Path.Combine(folder!.FullName, ".github", "workflows", "e2e-publish-docker.yml"));
    }
}
