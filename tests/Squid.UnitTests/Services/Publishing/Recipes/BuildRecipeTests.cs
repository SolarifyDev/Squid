using System.Linq;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Recipes.Build;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing.Recipes;

public class BuildRecipeTests
{
    private const string Starts = """{ "scripts": { "start": "node server.js" } }""";

    [Theory]
    [InlineData("package.json", BuildRecipe.FitsScore)]
    [InlineData("package.json yarn.lock", BuildRecipe.CannotBuildScore)]
    [InlineData("go.mod", BuildRecipe.CannotBuildScore)]
    [InlineData("package.json Dockerfile", 0)]
    [InlineData("notes.txt", 0)]
    public async Task AProjectInSource_FitsAlsoWhenItCannotBeBuilt(string files, int score)
    {
        new BuildRecipe().Match(await FactsOf(files)).Score.ShouldBe(score);
    }

    [Theory]
    [InlineData("package.json yarn.lock", "Squid cannot build with yarn yet")]
    [InlineData("go.mod", "Squid cannot build a project in go yet")]
    public async Task OneThatCannotBeBuilt_SaysWhy(string files, string reason)
    {
        var facts = await FactsOf(files);

        (await Should.ThrowAsync<RecipeInputInvalidException>(() => new BuildRecipe().RenderAsync(RecipeFacts.Context(facts), CancellationToken.None))).Message.ShouldContain(reason);
    }

    // Every score another recipe gives is a constant named ...Score.
    [Fact]
    public void OneThatCannotBeBuilt_IsTheLastChoice()
    {
        var others = typeof(BuildRecipe).Assembly.GetTypes().Where(t => t.IsAssignableTo(typeof(IDeployRecipe)) && t != typeof(BuildRecipe)).SelectMany(t => t.GetFields()).Where(f => f.IsLiteral && f.Name.EndsWith("Score")).Select(f => (int)f.GetRawConstantValue()).ToList();

        others.Count.ShouldBeGreaterThan(3);
        others.ShouldAllBe(score => score > BuildRecipe.CannotBuildScore);
    }

    // Versions uploaded by an earlier Squid have fewer facts, and the oldest no findings at all.
    [Fact]
    public async Task AVersionUploadedLongAgo_IsAskedForAgain()
    {
        var facts = RecipeFacts.Of((PackageFactKeys.NodePackageJson, "true"));

        facts.Findings = null;

        new DeployRecipeRegistry([new BuildRecipe()]).Select(facts).Candidates.Single().Score.ShouldBe(BuildRecipe.CannotBuildScore);
        (await Should.ThrowAsync<RecipeInputInvalidException>(() => new BuildRecipe().RenderAsync(RecipeFacts.Context(facts), CancellationToken.None))).Message.ShouldContain("Upload it again");
    }

    [Theory]
    [InlineData(true, BuildDescriptionKinds.Static, "node package-manager")]
    [InlineData(false, BuildDescriptionKinds.Node, "node package-manager start")]
    public async Task ThePlan_ShowsHowTheProjectIsBuilt(bool site, string kind, string choices)
    {
        var plan = await new BuildRecipe().RenderAsync(RecipeFacts.Context(RecipeFacts.Node(site)), CancellationToken.None);

        plan.Build.Kind.ShouldBe(kind);
        string.Join(' ', plan.Build.Choices.Select(c => c.Name)).ShouldBe(choices);
        RecipeFacts.ScriptOf(plan).ShouldContain(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(plan.Build.Dockerfile)), customMessage: "what is shown must be what is built");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePlan_SaysWhenTheProjectsOwnDockerfile_IsNotUsed(bool hasOne)
    {
        var facts = RecipeFacts.Node(site: false);

        if (hasOne) facts.Values[PackageFactKeys.MarkerDockerfile] = "true";

        var build = (await new BuildRecipe().RenderAsync(RecipeFacts.Context(facts), CancellationToken.None)).Build;

        build.LeavesOwnDockerfile.ShouldBe(hasOne);
        System.Text.Json.JsonSerializer.Serialize(build).Contains(nameof(BuildDescription.LeavesOwnDockerfile)).ShouldBe(hasOne);
    }

    private static Task<PackageFacts> FactsOf(string files) => Inspect.ZipAsync(files.Split(' ').Select(f => (f, f switch { "package.json" => Starts, "go.mod" => "module shop\n\ngo 1.24\n", _ => "FROM scratch" })).ToArray());
}
