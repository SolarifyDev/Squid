using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Releases.Exceptions;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.PublicValueChecks;
using Squid.Core.Services.Publishing.Recipes.Build;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.Node;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.DotNet;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.Python;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Constants;
using Squid.Message.Models.Publishing;
using Squid.UnitTests.Services.Publishing.Recipes;

namespace Squid.UnitTests.Services.Publishing.PublicValueChecks;

/// <summary>What a release made without publishing is asked: only of an app that Squid builds, and of every file its step could get.</summary>
public class ReleasePublicValuesTests
{
    private readonly PublicValueTestSupport _support = new();
    private readonly Mock<IBuiltInPackageDataProvider> _packages = new();

    public ReleasePublicValuesTests() => Store("shop", "1.0.0", "VITE_KEY=sk_live_abc123def456");

    // Most projects are none of publishing's: they read nothing more and hold nothing. Strict mocks throw on any call.
    [Theory]
    [InlineData("")]
    [InlineData("""{"description":"a project"}""")]
    [InlineData("""{"squidPublish":{"packageId":"shop","recipe":"dockerfile"}}""")]
    [InlineData("""{"squidPublish":{"packageId":"shop","recipe":"one of a newer Squid"}}""")]
    public async Task AProjectSquidDoesNotBuild_CostsNothing(string json)
    {
        var sut = new ReleasePublicValues(Registry(), Strict<IPublishedProjectDataProvider>(), Strict<IBuiltInPackageDataProvider>(), Strict<IBuiltInPackageVersionLock>(), Strict<IPublicValueGuard>(), Strict<IRepository>());

        (await sut.HoldConfirmedAsync(new Project { Json = json }, Command(("1.0.0", "shop")), null, CancellationToken.None)).ShouldBeNull();
        await sut.EnsureConfirmedAsync(new Project { Json = json }, Command(("1.0.0", "shop")), null, CancellationToken.None);
    }

    [Theory]
    [InlineData("shop")]
    [InlineData("SHOP")]
    [InlineData("")]
    [InlineData("other")]
    public async Task TheAppsPackage_IsLookedAt_WhateverTheSelectionCallsIt(string name)
    {
        Store("other", "1.0.0", "VITE_TITLE=Shop");

        (await Should.ThrowAsync<PublicValuesNotConfirmedException>(() => EnsureAsync(null, ("1.0.0", name)))).Message.ShouldContain(PublicValuesNotConfirmedException.InApps);
    }

    [Fact]
    public async Task APackageTheSelectionNamesInstead_IsLookedAtToo()
    {
        Store("shop", "2.0.0", "VITE_TITLE=Shop");
        Store("other", "2.0.0", "VITE_KEY=sk_live_abc123def456");

        await Should.ThrowAsync<PublicValuesNotConfirmedException>(() => EnsureAsync(null, ("2.0.0", "other")));
    }

    [Fact]
    public async Task EveryVersionOfTheStep_IsLookedAt()
    {
        Store("shop", "2.0.0", "VITE_TITLE=Shop");

        await EnsureAsync(null, ("2.0.0", "shop"));
        await Should.ThrowAsync<PublicValuesNotConfirmedException>(() => EnsureAsync(null, ("2.0.0", "shop"), ("1.0.0", "shop")));
    }

    // Publishing asked about one file. A true or false would let any other through.
    [Theory]
    [InlineData("AB12", true)]
    [InlineData("cd34", false)]
    [InlineData("", false)]
    public async Task OnlyTheFileThatWasAskedAbout_IsNotAskedAgain(string asked, bool passes)
    {
        var refusal = await Record.ExceptionAsync(() => EnsureAsync(asked, ("1.0.0", "shop")));

        (refusal is null).ShouldBe(passes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("#{Version}")]
    [InlineData("7.7.7")]
    public async Task AVersionThatCannotBeLookedAt_IsRefused(string version)
    {
        (await Should.ThrowAsync<ReleaseBuiltVersionUnknownException>(() => EnsureAsync(null, (version, "shop")))).Message.ShouldContain("'Extract'");
        await Should.ThrowAsync<ReleaseBuiltVersionUnknownException>(() => EnsureAsync(null));
    }

    // A Dockerfile the app was given is built with the project's files, as one Squid writes. One the version brings goes first, and is built as it always was.
    [Theory]
    [InlineData("ab12", false, true)]
    [InlineData("ab12", true, false)]
    [InlineData("", false, false)]
    public async Task AnAppWithADockerfileItWasGiven_IsAskedAboutToo(string sha, bool bringsItsOwn, bool asked)
    {
        Store("shop", "3.0.0", "VITE_KEY=sk_live_abc123def456", bringsItsOwn ? RecipeFacts.Of(RecipeFacts.Dockerfile()) : RecipeFacts.Of());

        var refusal = await Record.ExceptionAsync(() => EnsureAsync(new PublishedProjectMarker("shop", DockerfileRecipe.RecipeKind, "hash") { DockerfileSha256 = sha }, null, ("3.0.0", "shop")));

        (refusal is PublicValuesNotConfirmedException).ShouldBe(asked);
        if (!asked) refusal.ShouldBeNull();
    }

    // The check is where a release is stored. Another service that stores one itself would go around it.
    [Fact]
    public void OnlyTheReleaseService_StoresReleases()
    {
        var root = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(root, "src", "Squid.Core"))) root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("The sources were not found above the tests");

        var storing = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories).Where(f => StoresReleases(File.ReadAllText(f))).Select(Path.GetFileName);

        storing.ShouldBe(["ReleaseService.cs"]);
    }

    private static bool StoresReleases(string source) => Regex.Matches(source, @"IReleaseDataProvider (?<name>\w+)").Any(m => source.Contains($"{m.Groups["name"].Value}.CreateReleaseAsync(", StringComparison.Ordinal));

    private Task EnsureAsync(string asked, params (string Version, string Name)[] selected) => EnsureAsync(new PublishedProjectMarker("shop", BuildRecipe.RecipeKind, "hash"), asked, selected);

    private Task EnsureAsync(PublishedProjectMarker app, string asked, params (string Version, string Name)[] selected)
    {
        var projects = Mock.Of<IPublishedProjectDataProvider>(p => p.OwnedActionNamesAsync(5, SpecialVariables.ActionTypes.TentaclePackage, It.IsAny<CancellationToken>()) == Task.FromResult(new List<string> { "Extract" }));
        var project = new Project { DeploymentProcessId = 5, Json = app.ToJson() };

        return new ReleasePublicValues(Registry(), projects, _packages.Object, Mock.Of<IBuiltInPackageVersionLock>(), _support.Guard, Mock.Of<IRepository>()).EnsureConfirmedAsync(project, Command(selected), asked, CancellationToken.None);
    }

    private void Store(string packageId, string version, string line, PackageFacts facts = null)
    {
        var package = _support.Package(packageId, (".env", line));
        if (facts != null) package.Facts = PackageFactsJson.Serialize(facts);

        _packages.Setup(p => p.GetAsync(9, It.Is<string>(n => string.Equals(n, packageId, StringComparison.OrdinalIgnoreCase)), version, It.IsAny<CancellationToken>())).ReturnsAsync(package);
    }

    private static CreateReleaseCommand Command(params (string Version, string Name)[] selected) => new() { SelectedPackages = selected.Select(s => new CreateReleaseSelectedPackageDto { ActionName = "extract", FeedId = 9, PackageReferenceName = s.Name, Version = s.Version }).ToList() };

    private static DeployRecipeRegistry Registry() => new([new BuildRecipe([new NodeBuild(), new PythonBuild(), new DotNetBuild()]), new DockerfileRecipe()]);

    private static T Strict<T>() where T : class => new Mock<T>(MockBehavior.Strict).Object;
}
