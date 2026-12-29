using Shouldly;
using Squid.Core.Services.Publishing.Recipes.Build;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.DotNet;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.Node;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.Python;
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
        var ofNode = builds.SelectMany(i => i).Append("busybox:latest").Distinct().ToList();
        var pulled = ValuesOfTheWorkflow("images: ").Select(images => images.Split(' ')).ToList();

        pulled.Count.ShouldBe(4);
        pulled[0].ShouldBe(ofNode, ignoreOrder: true);
        pulled[1].ShouldBe(["busybox:latest", PythonDockerfile.ImageOf(PythonVersionChoice.Default)], ignoreOrder: true);
        pulled[2].ShouldBe(["busybox:latest", .. DotNetDockerfile.ImagesOf(new DotNetBuildChoices())], ignoreOrder: true);
        pulled[3].ShouldBe(ofNode, ignoreOrder: true);
    }

    // The last job names the opposite of every other: whatever is added later runs in one of them, and in no more than one.
    [Fact]
    public void TheWorkflowRunsEveryTestInOneOfItsJobs()
    {
        string[] named = [".PublishRecipeParts", ".PublishRecipePython", ".PublishRecipeDotNet"];
        var classes = GetType().Assembly.GetTypes().Where(t => t.GetCustomAttributesData().Any(a => a.AttributeType == typeof(TraitAttribute) && "PublishRecipeDockerE2E".Equals(a.ConstructorArguments[1].Value))).ToList();

        ValuesOfTheWorkflow("where: ").ShouldBe([.. named.Select(n => $"FullyQualifiedName~{n}"), string.Join('&', named.Select(n => $"FullyQualifiedName!~{n}"))]);
        LinesOfTheWorkflow().Single(l => l.Contains("--filter")).ShouldContain("--filter \"Category=PublishRecipeDockerE2E&${{ matrix.where }}\" ");
        classes.Select(c => Array.FindIndex(named, n => c.FullName!.Contains(n))).Distinct().Count().ShouldBe(4, "every job has tests; a job whose filter finds none is green and says nothing");
    }

    private static List<string> ValuesOfTheWorkflow(string key) => LinesOfTheWorkflow().Select(l => l.Trim()).Where(l => l.StartsWith(key, StringComparison.Ordinal)).Select(l => l[key.Length..]).ToList();

    private static IEnumerable<string> LinesOfTheWorkflow()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);

        while (folder != null && !File.Exists(Path.Combine(folder.FullName, "Squid.sln"))) folder = folder.Parent;

        return File.ReadLines(Path.Combine(folder!.FullName, ".github", "workflows", "e2e-publish-docker.yml"));
    }
}
