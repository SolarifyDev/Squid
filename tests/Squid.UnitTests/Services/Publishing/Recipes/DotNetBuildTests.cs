using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Recipes.Build;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.DotNet;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.Node;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.Python;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing.Recipes;

public class DotNetBuildTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "BuildDockerfiles");

    public static readonly Dictionary<string, DotNetBuildChoices> Recorded = new()
    {
        ["dotnet-10"] = new DotNetBuildChoices(),
        ["dotnet-8-with-newer-tools"] = new DotNetBuildChoices { Target = DotNetRelease.DotNet8, Sdk = DotNetRelease.DotNet11 }
    };

    public static TheoryData<string> Names() => new(Recorded.Keys);

    // ── Which version ───

    [Theory]
    [InlineData("<TargetFramework>net10.0</TargetFramework>", null, "10.0", 10)]
    [InlineData("<TargetFrameworks>net8.0;net11.0;netstandard2.1</TargetFrameworks>", null, "11.0", 11)]
    [InlineData("<TargetFrameworks>net8.0; net10.0</TargetFrameworks>", "dotnet 8.0", "8.0", 10)]
    [InlineData("<TargetFramework>net10.0</TargetFramework>", "dotnet 8.0", "10.0", 10)]
    [InlineData("<TargetFrameworks>net8.0;net9.0</TargetFrameworks>", "node 8.0", "9.0", 9)]
    [InlineData("<TargetFramework Condition=\"'$(X)' == ''\"> net9.0 </TargetFramework>", null, "9.0", 9)]
    public async Task TheNewestTargetIsBuilt_UnlessTheAppRunsWithAnother(string target, string before, string version, int sdk)
    {
        var draft = new DotNetBuild().Read(await Inspect.ZipAsync([("Shop.csproj", Web(target))]), before);

        draft.Problem.ShouldBeNull();
        draft.Shown.Single(c => c.Name == BuildChoiceNames.DotNet).Value.ShouldBe(version);
        draft.Dockerfile.ShouldContain($"FROM mcr.microsoft.com/dotnet/sdk:{sdk}.0.");
        draft.Dockerfile.ShouldContain($"FROM mcr.microsoft.com/dotnet/aspnet:{version}.");
        draft.Dockerfile.ShouldContain($"-f net{version} ");
    }

    [Theory]
    [InlineData("net8.0", "2026-11-10")]
    [InlineData("net9.0", "2026-11-10")]
    [InlineData("net10.0", null)]
    [InlineData("net11.0", null)]
    public async Task AVersionWithoutRepairs_IsBuiltAndSaidToBeOne(string target, string ended)
    {
        var draft = new DotNetBuild().Read(await Inspect.ZipAsync([("Shop.csproj", Web($"<TargetFramework>{target}</TargetFramework>"))]));

        draft.Shown.Single(c => c.Name == BuildChoiceNames.DotNet).SupportEnded.ShouldBe(ended);
    }

    [Fact]
    public async Task TheToolsAreAsNewAsTheNewestProjectBesideIt_AndTheTargetCanStandAbove()
    {
        var facts = await Inspect.ZipAsync(
        [
            ("Directory.Build.props", "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>"),
            ("src/Directory.Build.props", "<Project><PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup></Project>"),
            ("tests/Directory.Build.props", "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>"),
            ("src/Shop.Web/Shop.Web.csproj", Web("")),
            ("src/Lib/Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFrameworks>net9.0;net11.0</TargetFrameworks></PropertyGroup></Project>"),
            ("tests/Web.Tests/Web.Tests.csproj", Web("<TargetFramework>net9.0</TargetFramework><IsTestProject>true</IsTestProject>"))
        ]);
        var draft = new DotNetBuild().Read(facts);

        draft.Problem.ShouldBeNull();
        draft.Shown.Select(c => (c.Name, c.Value, c.Source.File)).ShouldBe([("dotnet", "9.0", "src/Directory.Build.props"), ("start", "src/Shop.Web/Shop.Web.csproj", "src/Shop.Web/Shop.Web.csproj")]);
        draft.Dockerfile.ShouldContain("dotnet/sdk:11.0.");
    }

    // ── What is refused ───

    [Theory]
    [InlineData("<TargetFramework>net6.0</TargetFramework>", "is for net6.0, and Squid builds for .NET 8 to 11")]
    [InlineData("<TargetFramework>net9.0-windows</TargetFramework>", "is for net9.0-windows")]
    [InlineData("<TargetFramework>net48</TargetFramework>", "Set its TargetFramework to net10.0")]
    [InlineData("<TargetFramework>$(Shared)</TargetFramework>", "is for $(Shared)")]
    [InlineData("", "Squid did not find which .NET Shop.csproj is for")]
    [InlineData("<TargetFramework>net10.0</TargetFramework></PropertyGroup><Target Name=\"x\"><Exec WorkingDirectory=\"c\" Command=\"npm install\" /></Target><PropertyGroup>", "one that is built with Node")]
    [InlineData("<TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><ProjectReference Include=\"..\\c\\c.esproj\" /></ItemGroup><PropertyGroup>", "one that is built with Node")]
    [InlineData("<TargetFramework>net10.0</TargetFramework><RestoreSources>https://api.nuget.org/v3/index.json;https://nuget.acme.example/v3</RestoreSources>", "Shop.csproj takes packages from 'nuget.acme.example'")]
    public async Task AProjectThatCannotBeBuilt_SaysTheNextStep(string content, string reason) => new DotNetBuild().Read(await Inspect.ZipAsync([("Shop.csproj", Web(content))])).Problem.ShouldNotBeNull().ShouldContain(reason);

    [Theory]
    [InlineData("Microsoft.NET.Sdk.BlazorWebAssembly", "runs in the browser with Blazor")]
    [InlineData("Microsoft.NET.Sdk.Worker", "answers no requests")]
    [InlineData("Microsoft.NET.Sdk", "has no web project")]
    public async Task WithoutAWebProject_ItSaysWhatItFound(string sdk, string reason) => new DotNetBuild().Read(await Inspect.ZipAsync([("Shop.csproj", $"<Project Sdk=\"{sdk}\"></Project>")])).Problem.ShouldContain(reason);

    [Fact]
    public async Task OfSeveralWebProjects_NoneIsChosen()
    {
        const string target = "<TargetFramework>net10.0</TargetFramework>";

        new DotNetBuild().Read(await Inspect.ZipAsync([("a/A.csproj", Web(target)), ("b/B.csproj", Web(target))])).Problem.ShouldContain("several web projects: a/A.csproj, b/B.csproj.");
    }

    [Fact]
    public async Task AVersionUploadedBefore_IsAskedForAgain()
    {
        var facts = await Inspect.ZipAsync([("Shop.csproj", Web("<TargetFramework>net10.0</TargetFramework>"))]);

        facts.Values.Remove(PackageFactKeys.DotNetWebProjects);

        new DotNetBuild().Read(facts).Problem.ShouldContain("Upload it again");
    }

    [Theory]
    [InlineData("{ \"dependencies\": { \"express\": \"5\" }, \"scripts\": { \"start\": \"x\" } }", "Microsoft.NET.Sdk.Web", "Node")]
    [InlineData("{ \"devDependencies\": { \"prettier\": \"3\" } }", "Microsoft.NET.Sdk.Web", ".NET")]
    [InlineData("{ \"scripts\": { \"start\": \"x\" } }", "Microsoft.NET.Sdk", "Node")]
    public async Task AProjectWithTwoLanguages_BelongsToTheOneOfItsFirstFramework(string package, string sdk, string language)
    {
        var facts = await Inspect.ZipAsync([("package.json", package), ("tools/T.csproj", $"<Project Sdk=\"{sdk}\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>")]);

        new BuildRecipe([new DotNetBuild(), new PythonBuild(), new NodeBuild()]).Match(facts).Reasons.Single().ShouldContain($"a {language} project");
    }

    // ── Logins ───

    [Theory]
    [InlineData("<add key=\"acme\" value=\"https://nuget.acme.example/v3/index.json\" />", "nuget.acme.example")]
    [InlineData("<add value='https://robot:hunter2@nuget.acme.example/v3' key='acme' />", "nuget.acme.example")]
    [InlineData("<add\n key=\"acme\"\n value=\"https://nuget.acme.example/v3\"\n/>", "nuget.acme.example")]
    [InlineData("<add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" /><add key=\"local\" value=\"./packages\" />", "")]
    [InlineData("<add key=\"acme\" value=\"https://nuget.acme.example/v3\" /></packageSources><disabledPackageSources><add key=\"acme\" value=\"true\" />", "")]
    public async Task ASourceOfPackages_IsNamedByItsHostAlone(string sources, string hosts)
    {
        foreach (var file in new[] { "nuget.config", "NuGet.Config", "src/NuGet.config" })
        {
            var facts = await Inspect.ZipAsync([("src/Shop.csproj", Web("<TargetFramework>net10.0</TargetFramework>")), (file, $"<configuration>\n<packageSources>{sources}</packageSources>\n<packageSourceCredentials><acme><add key=\"ClearTextPassword\" value=\"hunter2\" /></acme></packageSourceCredentials></configuration>")]);

            string.Join(' ', facts.Findings.Where(f => f.Key == PackageFindingKeys.PrivateRegistry).Select(f => f.Value)).ShouldBe(hosts);
            JsonSerializer.Serialize(facts).ShouldNotContain("hunter2");
        }
    }

    // ── The Dockerfile ───

    [Theory]
    [MemberData(nameof(Names))]
    public void TheDockerfile_IsTheRecordedOne(string name)
    {
        var actual = DotNetDockerfile.Write(Recorded[name]);
        var recorded = Path.Combine(Folder, name + ".Dockerfile");

        if (!File.Exists(recorded) || File.ReadAllText(recorded).Replace("\r\n", "\n") != actual) File.WriteAllText(Path.Combine(Folder, name + ".actual"), actual);

        File.Exists(recorded).ShouldBeTrue($"no recorded Dockerfile; what was written is in {Folder}/{name}.actual");
        actual.ShouldBe(File.ReadAllText(recorded).Replace("\r\n", "\n"), $"when the change is meant, copy {Folder}/{name}.actual over the recorded one");
    }

    [Fact]
    public void EveryChoice_GivesExactVersions_AndRunsNothingOfTheProjectWithAllRights()
    {
        foreach (var choices in from target in Enum.GetValues<DotNetRelease>() from sdk in Enum.GetValues<DotNetRelease>() select new DotNetBuildChoices { Target = target, Sdk = sdk })
        {
            var lines = DotNetDockerfile.Write(choices).TrimEnd('\n').Split('\n');

            DotNetDockerfile.ImagesOf(choices).ShouldAllBe(i => Regex.IsMatch(i, @":\d+\.\d+\.\d+$"));
            lines.TakeWhile(l => !l.StartsWith("COPY")).ShouldContain("USER 1000");
            lines.Last(l => l.StartsWith("USER ")).ShouldBe("USER 1000");
            string.Join('\n', lines).ShouldNotMatch(@"\{(Target|ForThisImage|ProgramFile|WebProject|TestProject)\}");
            JsonSerializer.Deserialize<string[]>(lines[^1]["CMD ".Length..]).Length.ShouldBe(3);
        }
    }

    [Fact]
    public void TheChoices_HoldNoText() => typeof(DotNetBuildChoices).GetProperties().ShouldAllBe(p => p.PropertyType.IsEnum);

    [Fact]
    public async Task NoWordOfTheProject_IsInTheScript()
    {
        var facts = await Inspect.ZipAsync([("README.md", ""), ("evil_name $(id)/evil_name';x.csproj", Web("<TargetFramework>net10.0</TargetFramework><AssemblyName>evil_name</AssemblyName>"))]);
        var plan = await new BuildRecipe([new DotNetBuild()]).RenderAsync(RecipeFacts.Context(facts), CancellationToken.None);

        RecipeFacts.ScriptOf(plan).ShouldNotContain("evil_name");
        plan.Build.Dockerfile.ShouldNotContain("evil_name");
    }

    private static string Web(string content) => $"<Project Sdk=\"Microsoft.NET.Sdk.Web\">\n<PropertyGroup>\n{content}\n</PropertyGroup>\n</Project>";
}
