using Squid.Core.Services.Publishing.Recipes.Build;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.DotNet;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>
/// Fidelity tier: HIGH. The real recipe reads small .NET solutions, and its real script builds and runs them on a real Docker host with packages from the real index.
/// </summary>
[Trait("Category", "PublishRecipeDockerE2E")]
public sealed class PublishRecipeDotNetDockerE2ETests : PublishRecipeDockerTest
{
    private const string Web = "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><RuntimeIdentifier>win-x64</RuntimeIdentifier><PublishSingleFile>true</PublishSingleFile></PropertyGroup><ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /><PackageReference Include=\"Newtonsoft.Json\" Version=\"13.0.3\" /></ItemGroup></Project>";
    private const string Program = "var app = WebApplication.CreateBuilder(args).Build();\napp.UseStaticFiles();\napp.MapGet(\"/\", () => Newtonsoft.Json.JsonConvert.SerializeObject(new[] { Lib.Name, app.Configuration[\"Greeting\"], File.ReadAllText(\"/proc/self/status\").Split('\\n').First(l => l.StartsWith(\"Uid\")).Split('\\t')[1] }));\napp.Run();\n";

    [Fact]
    public async Task ASolution_IsBuiltAndAnswers_AsAnOrdinaryUser_AndItsNextVersionTakesItsPlace()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var ended = await app.DeployAsync(new BuildRecipe([new DotNetBuild()]), Solution("first"));

        ended.ExitCode.ShouldBe(0, ended.Describe("the solution must be built and answer"));
        (await app.GetAsync("/")).ShouldBe("[\"first\",\"hello\",\"1000\"]");
        (await app.GetAsync("/a.txt")).ShouldBe("a file");

        ended = await app.DeployAsync(new BuildRecipe([new DotNetBuild()]), Solution("second"), version: "1.0.1");

        ended.ExitCode.ShouldBe(0, ended.Describe("the next version must be built"));
        (await app.GetAsync("/")).ShouldContain("second");

        var watch = System.Diagnostics.Stopwatch.StartNew();

        Run("docker", ["stop", app.ContainerName], null, TimeSpan.FromSeconds(30));

        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(8), "Docker kills an app that has not ended after 10 seconds");
    }

    [Fact]
    public async Task ACodeThatDoesNotCompile_FailsWithTheLineThatSaysWhy()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var ended = await app.DeployAsync(new BuildRecipe([new DotNetBuild()]), [.. Solution("first"), ("src/Shop Web/Broken.cs", "class Broken { Missing x; }\n")]);

        ended.ExitCode.ShouldNotBe(0);
        ended.Output.ShouldContain("error CS0246");
    }

    // The source has no login of its own in the settings, so the project is accepted; only the script sees what else the file holds.
    [Fact]
    public async Task ALoginInTheSettingsOfNuGet_StopsBeforeAnythingIsBuilt()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        const string settings = "<configuration><packageSourceCredentials><acme><add key=\"Username\" value=\"robot\" /><add key=\"ClearTextPassword\" value=\"private-1\" /></acme></packageSourceCredentials></configuration>";
        var ended = await app.DeployAsync(new BuildRecipe([new DotNetBuild()]), [.. Solution("first"), ("src/NuGet.Config", settings)]);

        ended.ExitCode.ShouldNotBe(0);
        ended.Output.ShouldContain("src/NuGet.Config holds a login for packages");
        ended.Output.ShouldNotContain("private-1");
        Run("docker", ["images", "-q", "--filter", $"label=squid.app={app.ContainerName}"], null, TimeSpan.FromSeconds(30)).Output.Trim().ShouldBeEmpty();
    }

    private static (string, string)[] Solution(string name) =>
    [
        ("global.json", "{ \"sdk\": { \"version\": \"10.0.100\", \"rollForward\": \"disable\" } }"),
        ("src/Shop Web/Shop Web.csproj", Web), ("src/Shop Web/Program.cs", Program), ("src/Shop Web/appsettings.json", "{ \"Greeting\": \"hello\" }"), ("src/Shop Web/wwwroot/a.txt", "a file"),
        ("src/Lib/Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>"), ("src/Lib/Lib.cs", $"public static class Lib {{ public static string Name = \"{name}\"; }}")
    ];
}
