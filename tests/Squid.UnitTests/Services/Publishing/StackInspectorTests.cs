using System.Linq;
using System.Text;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>What a project is made with, over real archives: the cases a whole sample (<see cref="ProjectSampleGoldenTests"/>) does not show, and the bounds on what is read.</summary>
public class StackInspectorTests
{
    [Theory]
    [InlineData("requirements.txt", "Django==5.1", "django")]
    [InlineData("requirements.txt", "# django\nflask", "flask")]
    [InlineData("requirements.txt", "django-extensions", null)]
    [InlineData("pyproject.toml", "dependencies = [\"fastapi>=0.1\", \"uvicorn\"]", "fastapi")]
    [InlineData("pyproject.toml", "[tool.poetry.dependencies]\nflask = \"^3.0\"", "flask")]
    [InlineData("pyproject.toml", "name = \"flask\"", null)]
    [InlineData("Pipfile", "[packages]\nstreamlit = \"*\"", "streamlit")]
    [InlineData("package.json", "{\"name\":\"express\",\"scripts\":{\"next\":\"1\"}}", null)]
    [InlineData("package.json", "{\"dependencies\":{\"a\":{\"next\":\"1\"}}}", null)]
    [InlineData("package.json", "{\"dependencies\":{\"next\":\"1\"", null)]
    [InlineData("package.json", "[\"next\"]", null)]
    [InlineData("Cargo.toml", "[dependencies]\naxum = \"0.8\"", "axum")]
    [InlineData("mix.exs", "[{:phoenix, \"~> 1.7\"}]", "phoenix")]
    [InlineData("build.gradle.kts", "id(\"org.springframework.boot\") version \"3.4.0\"", "spring-boot")]
    public async Task Framework_IsToldFromWhatTheProjectDependsOn(string file, string text, string expected)
    {
        var facts = await Inspect.ZipAsync((file, text));

        Values(facts, PackageFindingKeys.Framework).ShouldBe(expected == null ? [] : [expected]);
        facts.Values.Keys.ShouldNotContain(k => k.StartsWith(PackageFactKeys.InspectorFailedPrefix));
    }

    [Fact]
    public async Task AServersFramework_ComesBeforeWhatOnlyBuildsItsPages()
    {
        var facts = await Inspect.ZipAsync(("package.json", """{"devDependencies":{"vite":"6"}}"""), ("requirements.txt", "django"));

        Values(facts, PackageFindingKeys.Framework).ShouldBe(["django", "vite"]);
    }

    [Theory]
    [InlineData("a.csproj", true)]
    [InlineData("src/One/Two/App.CSPROJ", true)]
    [InlineData("1/2/3/4/App.csproj", true)]
    [InlineData("1/2/3/4/5/App.csproj", false)]
    [InlineData("App.csproj.user", false)]
    public async Task AProjectFile_IsFoundByItsEnding_AFewFoldersDeep(string path, bool found)
    {
        var facts = await Inspect.ZipAsync((path, "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />"), ("readme.md", "1"));

        Values(facts, PackageFindingKeys.Framework).ShouldBe(found ? ["aspnetcore"] : []);
    }

    [Fact]
    public async Task OnlySoManyProjectFiles_AreRead()
    {
        var files = Enumerable.Range(0, PackageArchiveScanner.MaxPatternFiles).Select(i => ($"p{i:00}/a.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />"));

        var facts = await Inspect.ZipAsync([.. files, ("z/web.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />")]);

        Values(facts, PackageFindingKeys.Language).ShouldBe(["dotnet"]);
        Values(facts, PackageFindingKeys.Framework).ShouldBeEmpty();
        NotRead(facts).ShouldBe(("1", "z/web.csproj"));
    }

    [Fact]
    public async Task ProjectFilesTooBigToRead_AreSaid_AndTheOthersAreRead()
    {
        var facts = await Inspect.ZipAsync(("app/a.csproj", new string(' ', PackageArchiveTextReader.MaxTextBytes + 1)), ("app/b.csproj", new string(' ', PackageArchiveScanner.MaxPatternTextLength)), ("app/c.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />"), ("app/d.csproj", "<Project />"));

        Values(facts, PackageFindingKeys.Language).ShouldBe(["dotnet"]);
        NotRead(facts).ShouldBe(("3", "a.csproj"));
    }

    [Fact]
    public async Task EveryProjectFileRead_IsNotWorthSaying()
    {
        var facts = await Inspect.ZipAsync(("a.csproj", "<Project />"), ("App.csproj.user", "1"), ("1/2/3/4/5/App.csproj", "<Project />"));

        facts.Findings.ShouldNotContain(f => f.Key == PackageFindingKeys.FilesNotRead);
    }

    /// <summary>Where a file sits in the archive must not decide whether it is read, and publishing needs the port.</summary>
    [Fact]
    public async Task ManyBigProjectFiles_TakeNothingFromAFileThatIsLookedForByName()
    {
        var files = Enumerable.Range(0, 4).Select(i => ($"p{i}/a.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />" + new string(' ', 1_000_000)));

        var facts = await Inspect.ZipAsync([.. files, ("Dockerfile", "FROM scratch\nEXPOSE 8080\n" + new string('#', 300_000))]);

        facts.Get(PackageFactKeys.DockerfileExposePort).ShouldBe("8080");
        facts.Get(PackageFactKeys.FilesOversized).ShouldBeNull();
        NotRead(facts).ShouldBe(("3", "p1/a.csproj"));
    }

    [Theory]
    [InlineData("github.com/redis/go-redis/v9 v9.0.0", true)]
    [InlineData("github.com/redis/go-redis/v9 v9.0.0 // pinned", true)]
    [InlineData("github.com/redis/go-redis/v9 v9.0.0 // indirect", false)]
    [InlineData("github.com/redis/go-redis/v9 v9.0.0 //indirect; pinned", false)]
    public async Task ALibraryOfALibrary_IsNotOneOfTheProject(string line, bool found)
    {
        var facts = await Inspect.ZipAsync(("go.mod", $"module a.com/b\nrequire (\n\t{line}\n)"));

        Values(facts, PackageFindingKeys.Service).ShouldBe(found ? ["redis"] : []);
    }

    [Fact]
    public async Task OnlySoMuchText_IsKept_AndWhatIsLeftOutIsSaid()
    {
        var filler = new string(' ', 1_000_000);
        var files = new[] { "go.mod", "Cargo.toml", "Gemfile", "pom.xml" }.Select(name => (name, filler));

        var facts = await Inspect.ZipAsync([.. files, ("package.json", """{"dependencies":{"next":"1"}}""" + filler)]);

        facts.Get(PackageFactKeys.FilesOversized).ShouldBe("package.json");
        Values(facts, PackageFindingKeys.Framework).ShouldBeEmpty();
    }

    [Fact]
    public async Task AVersion_IsTakenFromTheFileMadeToPinIt_AndOnlyForALanguageTheProjectHas()
    {
        var facts = await Inspect.ZipAsync(("pyproject.toml", "requires-python = \">=3.10\""), (".python-version", "3.12\n"), (".nvmrc", "22"));

        facts.Findings.Where(f => f.Key.StartsWith("language.")).Select(f => (f.Key, f.Value, f.Source.File)).ShouldBe([("language.python.version", "3.12", ".python-version")]);
    }

    [Theory]
    [InlineData("java {\n  toolchain {\n    languageVersion = JavaLanguageVersion.of(17)", "17")]
    [InlineData("sourceCompatibility = '21'", "21")]
    [InlineData("// sourceCompatibility = 17", null)]
    [InlineData("sourceCompatibility = JavaVersion.VERSION_17", "17")]
    public async Task TheJavaVersionOfAGradleBuild_IsRead(string text, string expected)
    {
        var facts = await Inspect.ZipAsync(("build.gradle", text));

        facts.Findings.SingleOrDefault(f => f.Key == PackageFindingKeys.LanguageVersion("java"))?.Value.ShouldBe(expected);
        facts.Findings.Any(f => f.Key == PackageFindingKeys.LanguageVersion("java")).ShouldBe(expected != null);
    }

    [Fact]
    public async Task ADependencyOfAService_NeedsAPerson_AndIsLessSureThanAFramework()
    {
        var facts = await Inspect.ZipAsync(("package.json", """{"dependencies":{"express":"5","pg":"8"}}"""));

        facts.Findings.Where(f => f.Key is PackageFindingKeys.Framework or PackageFindingKeys.Service).Select(f => (f.Value, f.Confidence, f.NeedsPerson)).ShouldBe([("express", FindingConfidence.High, false), ("postgresql", FindingConfidence.Medium, true)]);
    }

    [Theory]
    [InlineData("requirements.txt", "a")]
    [InlineData("go.mod", "a.a/")]
    [InlineData("build.gradle", "'a:")]
    [InlineData("package.json", "[")]
    [InlineData("a.csproj", "<PackageReference ")]
    public async Task AHostileFile_CostsNeitherTheFindingsNorMuchTime(string file, string repeated)
    {
        var text = new StringBuilder().Insert(0, repeated, 900_000 / repeated.Length).ToString();
        var started = System.Diagnostics.Stopwatch.StartNew();

        var facts = await Inspect.ZipAsync((file, text), ("composer.json", """{"require":{"laravel/framework":"12"}}"""));

        Values(facts, PackageFindingKeys.Framework).ShouldBe(["laravel"]);
        started.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public void EveryRule_HasAFileOrPatternOfItsOwn_AndAKnownLanguage()
    {
        StackRules.Manifests.Select(r => r.File).ShouldBeUnique();
        StackRules.Files.Select(r => r.File).ShouldBeUnique();

        var languages = StackRules.Manifests.Select(r => r.Language).ToHashSet();

        StackRules.Dependencies.Select(r => r.Language).ShouldAllBe(l => languages.Contains(l));
        StackRules.Versions.Select(r => r.Language).ShouldAllBe(l => languages.Contains(l));
    }

    private static (string Count, string First) NotRead(PackageFacts facts)
    {
        var finding = facts.Findings.Single(f => f.Key == PackageFindingKeys.FilesNotRead);

        return (finding.Value, finding.Source.File);
    }

    private static IEnumerable<string> Values(PackageFacts facts, string key) => (facts.Findings ?? []).Where(f => f.Key == key).Select(f => f.Value);
}
