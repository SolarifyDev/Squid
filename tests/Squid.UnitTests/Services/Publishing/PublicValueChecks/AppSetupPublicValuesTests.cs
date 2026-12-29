using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.PublicValueChecks;
using Squid.Core.Services.Publishing.Recipes.Build;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.Node;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.DotNet;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.Python;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Message.Commands.Apps;
using Squid.Message.Models.Publishing;
using Squid.UnitTests.Services.Publishing.Recipes;

namespace Squid.UnitTests.Services.Publishing.PublicValueChecks;

/// <summary>What is asked before a run is made: exactly what the run could not settle without the person.</summary>
public class AppSetupPublicValuesTests
{
    private readonly PublicValueTestSupport _support = new() { PersonIsThere = true };
    private readonly BuiltInPackage _package;
    private Project _project;

    public AppSetupPublicValuesTests()
    {
        _package = _support.Package("shop", (".env", "VITE_KEY=sk_live_abc123def456"));
        _package.Facts = PackageFactsJson.Serialize(RecipeFacts.Node(site: true));
    }

    [Fact]
    public async Task WhatThePersonNames_IsHandedOver_AndStoredByNobodyYet()
    {
        (await ConfirmAsync("VITE_KEY")).Single().Name.ShouldBe("VITE_KEY");

        _support.Stored.Rows.ShouldBeEmpty();
        await Should.ThrowAsync<PublicValuesNotConfirmedException>(() => ConfirmAsync());
    }

    // The word would be lost with this request, and the run would end by asking for it.
    [Fact]
    public async Task WithoutAKey_ARunCannotKeepTheWord_AndSaysSo()
    {
        _support.Hasher = PublicValueTestSupport.HasherWith("");

        (await Should.ThrowAsync<PublicValuesNotConfirmedException>(() => ConfirmAsync("VITE_KEY"))).Message.ShouldContain(PublicValuesNotConfirmedException.NothingToKeepItWith);
    }

    // Publishing refuses the first three with a reason of its own, and builds nothing in the last.
    [Theory]
    [InlineData("another file")]
    [InlineData("never inspected")]
    [InlineData("an app the person did not name")]
    [InlineData("runs with its Dockerfile")]
    public async Task WhatIsNotAboutPublicValues_IsLeftToTheRun(string what)
    {
        if (what == "another file") _package.Sha256 = "cd34";
        if (what == "never inspected") _package.Facts = null;
        if (what == "an app the person did not name") _project = new Project { Id = 7 };
        if (what == "runs with its Dockerfile") _package.Facts = PackageFactsJson.Serialize(RecipeFacts.Node(site: true, RecipeFacts.Dockerfile(), (PackageFactKeys.DockerfileExposePort, "8080")));

        (await ConfirmAsync("VITE_KEY")).ShouldBeEmpty();
    }

    // The run builds the Dockerfile the app was given, so it would stop and ask with nobody there.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task AnAppWithADockerfileItWasGiven_IsAskedAboutBeforeItsRun(bool bringsItsOwn, bool asked)
    {
        _project = new Project { Id = 7, Json = (new PublishedProjectMarker("shop", DockerfileRecipe.RecipeKind, "h") { DockerfileSha256 = "ab12" }).ToJson() };
        _projectId = 7;
        _package.Facts = PackageFactsJson.Serialize(bringsItsOwn ? RecipeFacts.Of(RecipeFacts.Dockerfile(), (PackageFactKeys.DockerfileExposePort, "8080")) : RecipeFacts.Of());

        (await ConfirmAsync("VITE_KEY")).Count.ShouldBe(asked ? 1 : 0);
    }

    private int? _projectId;

    private Task<System.Collections.Generic.IReadOnlyList<PublicValueConfirmation>> ConfirmAsync(params string[] names)
    {
        var feeds = Mock.Of<IBuiltInFeedLocator>(f => f.GetAsync(3, It.IsAny<CancellationToken>()) == Task.FromResult(new ExternalFeed { Id = 9 }));
        var packages = Mock.Of<IBuiltInPackageDataProvider>(p => p.GetAsync(9, "shop", "1.0.0", It.IsAny<CancellationToken>()) == Task.FromResult(_package));
        var projects = Mock.Of<IPublishedProjectDataProvider>(p => p.FindByPackageAsync(3, "shop", It.IsAny<CancellationToken>()) == Task.FromResult(_project));

        return new AppSetupPublicValues(feeds, packages, projects, new DeployRecipeRegistry([new BuildRecipe([new NodeBuild(), new PythonBuild(), new DotNetBuild()]), new DockerfileRecipe()]), _support.Guard).ConfirmAsync(new StartAppSetupCommand { SpaceId = 3, ProjectId = _projectId, PackageId = " shop ", Version = "1.0.0", PackageSha256 = "AB12", ConfirmedPublicNames = [.. names] }, CancellationToken.None);
    }
}
