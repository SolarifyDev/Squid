using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.AppDockerfiles;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Recipes.Build;
using Squid.Core.Services.Publishing.Recipes.StaticSite;
using Squid.Message.Commands.Publishing;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.Publishing;
using Squid.UnitTests.Services.Publishing.Recipes;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>The Dockerfile an app is given: which one a publish uses, what is kept, and what is refused.</summary>
public partial class PublishServiceTests
{
    private const string Text = "FROM nginx:1.27\nEXPOSE 80\nCMD [\"nginx\"]\n";
    private const string OtherText = "FROM nginx:1.28\nEXPOSE 81\nCMD [\"nginx\"]\n";

    private static string ShaOf(string text) => new AppDockerfileCheck().Check(text).Sha256;

    private static string TextOf(string name) => name switch { "one" => Text, "other" => OtherText, _ => name };

    // "lost": the project says that there was one and the steps have none, as an older server leaves it.
    private void GivenAnAppWithDockerfile(string has, PackageFacts facts = null, string recipe = "dockerfile", IReadOnlyList<AppPart> parts = null)
    {
        StoredPackage(facts ?? Facts());
        PreviewsAsANewProject();
        _channels.Setup(c => c.GetDefaultChannelByProjectIdAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(new Channel { Id = 70 });

        if (has == null) return;

        var sha = has switch { "never" => null, "taken" => "", "lost" => ShaOf(Text), _ => ShaOf(TextOf(has)) };
        List<string> stored = has is "never" or "taken" or "lost" ? [null, null] : [null, DockerfileOfApp.Write(TextOf(has))];

        _data.Setup(d => d.FindByPackageAsync(SpaceId, "Acme.Web", It.IsAny<CancellationToken>())).ReturnsAsync(new Project { Id = 7, SpaceId = SpaceId, DeploymentProcessId = 77, Json = new PublishedProjectMarker("Acme.Web", recipe, "h") { DockerfileSha256 = sha, Parts = parts }.ToJson() });
        _data.Setup(d => d.OwnedActionPropertyValuesAsync(77, null, SpecialVariables.Publishing.AppDockerfile, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
    }

    private void GivenAReleaseWithDockerfile(string text)
    {
        var action = new DeploymentActionSnapshotDataDto();

        if (text != null) action.Properties[SpecialVariables.Publishing.AppDockerfile] = DockerfileOfApp.Write(text);

        _previewed = new PlanApplicationPreview { ProjectId = 7, ChannelId = 70, ProjectName = "Acme Web", Process = PublishProcessChange.Keep, Plan = new DeploymentPlan() };
        _releaseData.Setup(r => r.GetReleaseByVersionAsync(7, 70, "1.2.3", It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseEntity { Id = 555, Version = "1.2.3", ProjectDeploymentProcessSnapshotId = ProcessSnapshotId });
        _snapshots.Setup(s => s.LoadProcessSnapshotAsync(ProcessSnapshotId, It.IsAny<CancellationToken>())).ReturnsAsync(new DeploymentProcessSnapshotDto { Data = new DeploymentProcessSnapshotDataDto { StepSnapshots = [new DeploymentStepSnapshotDataDto { ActionSnapshots = [action] }] } });
    }

    private static PublishPackageCommand WithDockerfile(string text, string recipe = null)
    {
        var command = Command(recipe);
        command.Dockerfile = text;

        return command;
    }

    private async Task<string> RefusalOf(PublishPackageCommand command)
    {
        var refused = await Should.ThrowAsync<RecipeInputInvalidException>(() => Service().PublishAsync(command, CancellationToken.None));

        refused.Input.ShouldBe("dockerfile");
        (await Should.ThrowAsync<RecipeInputInvalidException>(() => Service().PreviewAsync(command, CancellationToken.None))).Reason.ShouldBe(refused.Reason, "a preview refuses what publishing refuses");
        _deploymentCommands.ShouldBeEmpty();

        return refused.Reason;
    }

    // has, given → the one it is published with, and what the project remembers. "": there was one, and there is none now.
    [Theory]
    [InlineData(null, "one", "one", "one")]
    [InlineData("never", "one", "one", "one")]
    [InlineData("one", null, "one", "one")]
    [InlineData("one", "one", "one", "one")]
    [InlineData("one", "other", "other", "other")]
    [InlineData("taken", "one", "one", "one")]
    [InlineData("lost", "one", "one", "one")]
    public async Task TheDockerfile_IsTheOneGiven_ElseTheOneTheAppHas(string has, string given, string used, string remembered)
    {
        GivenAnAppWithDockerfile(has);

        await Service().PublishAsync(WithDockerfile(TextOf(given)), CancellationToken.None);

        var application = _applications.Single();

        application.RecipeKind.ShouldBe("dockerfile");
        application.DockerfileSha256.ShouldBe(ShaOf(TextOf(remembered)));
        application.Plan.Steps[1].Actions[0].Properties[SpecialVariables.Publishing.AppDockerfile].ShouldBe(DockerfileOfApp.Write(TextOf(used)));
        RecipeFacts.ScriptOf(application.Plan).ShouldContain(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(TextOf(used))));
    }

    [Theory]
    [InlineData("never", null, null)]
    [InlineData("never", "", null)]
    [InlineData("taken", null, "")]
    [InlineData("one", "", "")]
    [InlineData("lost", "", "")]
    public async Task WithoutOne_TheRecipeIsChosenAsForAnyProject_AndTheStepsHoldNone(string has, string given, string remembered)
    {
        GivenAnAppWithDockerfile(has, RecipeFacts.Node(site: false), has is "one" or "lost" ? "dockerfile" : "build");

        await Service().PublishAsync(WithDockerfile(given), CancellationToken.None);

        var application = _applications.Single();

        application.RecipeKind.ShouldBe(BuildRecipe.RecipeKind);
        application.DockerfileSha256.ShouldBe(remembered);
        application.Plan.Steps.SelectMany(s => s.Actions).ShouldAllBe(a => !a.Properties.ContainsKey(SpecialVariables.Publishing.AppDockerfile));
    }

    [Fact]
    public async Task AnAppThatNeverHadOne_IsNotLookedAt()
    {
        GivenAnAppWithDockerfile("never", StaticAndDockerfile());

        await Service().PublishAsync(Command(), CancellationToken.None);

        _data.Verify(d => d.OwnedActionPropertyValuesAsync(It.IsAny<int>(), It.IsAny<string>(), SpecialVariables.Publishing.AppDockerfile, It.IsAny<CancellationToken>()), Times.Never);
    }

    // Every problem at once, each with its line, and no word of the text.
    [Fact]
    public async Task ATextWithProblems_IsRefused_WithEachAndItsLine()
    {
        GivenAnAppWithDockerfile(null);

        var reason = await RefusalOf(WithDockerfile("FROM nginx:1.27\nENV API_KEY=sk_live_abc123def456\nADD https://files.example/tool.tgz /tool\n"));

        reason.ShouldContain("Line 2: ");
        reason.ShouldContain("Line 3: ");
        reason.ShouldNotContain("sk_live");
        reason.ShouldNotContain("files.example");
    }

    [Theory]
    [InlineData("   \n", "empty")]
    [InlineData("\r\n", "empty")]
    public async Task OnlyAnEmptyText_TakesItAway(string given, string said)
    {
        GivenAnAppWithDockerfile("one");

        (await RefusalOf(WithDockerfile(given))).ShouldContain(said);
    }

    // It was taken once. A rule that came later must not keep the app from being published.
    [Fact]
    public async Task TheOneTheAppHas_IsUsedAsItIs()
    {
        const string old = "FROM nginx:1.27\nEXPOSE 80\nENV API_KEY=sk_live_abc123def456\nCMD [\"nginx\"]\n";
        GivenAnAppWithDockerfile(old);

        await Service().PublishAsync(Command(), CancellationToken.None);

        _applications.Single().DockerfileSha256.ShouldBe(ShaOf(old));
        _deploymentCommands.Clear();
        await RefusalOf(WithDockerfile(old));
    }

    [Fact]
    public async Task ADockerfileOfTheProject_GoesFirst_AndTheOtherIsKept()
    {
        GivenAnAppWithDockerfile("one", DockerfileOnly());

        await Service().PublishAsync(Command(), CancellationToken.None);
        var preview = await Service().PreviewAsync(Command(), CancellationToken.None);

        var application = _applications[0];

        application.DockerfileSha256.ShouldBe(ShaOf(Text));
        application.Plan.Steps[1].Actions[0].Properties[SpecialVariables.Publishing.AppDockerfile].ShouldBe(DockerfileOfApp.Write(Text));
        RecipeFacts.ScriptOf(application.Plan).ShouldNotContain("read_squid_var DOCKERFILE");
        preview.Build.ShouldSatisfyAllConditions(b => b.UsesOwnDockerfile.ShouldBeTrue(), b => b.DockerfileSha256.ShouldBe(ShaOf(Text)));
    }

    // It is kept by whatever recipe is named, and comes back when none is.
    [Theory]
    [InlineData("static-site")]
    [InlineData("build")]
    [InlineData("kubernetes-containers")]
    public async Task AnotherRecipeThatIsNamed_KeepsIt_AndSaysSo(string recipe)
    {
        var facts = RecipeFacts.Node(site: false, RecipeFacts.Static(), RecipeFacts.StaticDir("."));
        GivenAnAppWithDockerfile("one", facts);
        var command = Command(recipe);
        if (recipe == "kubernetes-containers") (command.Inputs, _targets) = (new() { ["image"] = "acme/web:1" }, []);

        await Service().PublishAsync(command, CancellationToken.None);

        _applications.Single().Plan.Steps[^1].Actions[^1].Properties.ShouldContainKey(SpecialVariables.Publishing.AppDockerfile);
        _applications.Single().DockerfileSha256.ShouldBe(ShaOf(Text));
    }

    [Theory]
    [InlineData("static-site", null)]
    [InlineData(null, "static-site")]
    public async Task OneThatIsGiven_WithARecipeThatBuildsNone_IsRefused(string named, string inSquidYaml)
    {
        var facts = StaticOnly();
        if (inSquidYaml != null) facts.Values[PackageFactKeys.SquidRecipe] = inSquidYaml;
        GivenAnAppWithDockerfile(null, facts);

        (await RefusalOf(WithDockerfile(Text, named))).ShouldContain("Name the recipe dockerfile");

        await Service().PublishAsync(WithDockerfile(Text, "dockerfile"), CancellationToken.None);
        _applications.Last().RecipeKind.ShouldBe("dockerfile");
    }

    [Theory]
    [InlineData(null, "api worker", null, "one", "publish the project as another app")]
    [InlineData("never", null, "api worker", "one", "publish the project as another app")]
    [InlineData("never", null, "", "one", "publish the project as another app")]
    [InlineData("one", "api worker", null, null, "Give an empty Dockerfile together with the parts")]
    public async Task AnAppOfSeveralParts_TakesNone(string has, string parts, string hasParts, string given, string help)
    {
        GivenAnAppWithDockerfile(has, DockerfileOnly(), parts: Parts(hasParts));
        var command = WithDockerfile(TextOf(given));
        command.Parts = Parts(parts);

        (await RefusalOf(command)).ShouldContain(help);
    }

    [Fact]
    public async Task TakenAway_TheAppCanGetParts()
    {
        GivenAnAppWithDockerfile("one", DockerfileOnly());
        var command = WithDockerfile("");
        command.Parts = Parts("api worker");

        await Service().PublishAsync(command, CancellationToken.None);

        _applications.Single().ShouldSatisfyAllConditions(a => a.DockerfileSha256.ShouldBe(""), a => a.Parts.Count.ShouldBe(2));
    }

    // An older server published the app: it knows nothing of the text, and makes the steps without it.
    [Fact]
    public async Task OneThatAnOlderServerLeftOut_IsAskedForAgain_RatherThanSayingThereNeverWasOne()
    {
        GivenAnAppWithDockerfile("lost", RecipeFacts.Node(site: false), "build");

        var reason = await RefusalOf(Command());

        reason.ShouldContain(ShaOf(Text));
        reason.ShouldContain("Give it again, or give an empty one");
    }

    // Neither needs the one that is gone. The project still remembers it, for the version that will.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneThatIsLost_IsNotAskedFor_WhereItWouldNotBeUsed(bool ownDockerfile)
    {
        GivenAnAppWithDockerfile("lost", ownDockerfile ? DockerfileOnly() : StaticOnly());

        await Service().PublishAsync(Command(ownDockerfile ? null : StaticSiteRecipe.RecipeKind), CancellationToken.None);

        _applications.Single().DockerfileSha256.ShouldBe(ShaOf(Text));
    }

    // given, that of the release → whether the version is published again as it was. The app itself has "one".
    [Theory]
    [InlineData(null, "other", "other")]
    [InlineData(null, null, null)]
    [InlineData("other", "other", "other")]
    [InlineData("one", "other", "refused")]
    [InlineData("one", null, "refused")]
    [InlineData("", "other", "refused")]
    [InlineData("", null, null)]
    public async Task AVersionWithARelease_IsBuiltAsItWas_OrIsRefused(string given, string released, string published)
    {
        GivenAnAppWithDockerfile("one", RecipeFacts.Node(site: false));
        GivenAReleaseWithDockerfile(TextOf(released));

        var refused = await Record.ExceptionAsync(() => Service().PublishAsync(WithDockerfile(TextOf(given)), CancellationToken.None));
        var preview = await Record.ExceptionAsync(() => Service().PreviewAsync(WithDockerfile(TextOf(given)), CancellationToken.None));

        preview?.Message.ShouldBe(refused?.Message);

        if (published == "refused")
        {
            refused.ShouldBeOfType<ReleaseWithoutSettingsException>().ShouldSatisfyAllConditions(r => r.Missing.ShouldBe("dockerfile"), r => r.Input.ShouldBe("dockerfile"), r => r.Reason.ShouldContain("new version"));
            _deploymentCommands.ShouldBeEmpty();
            return;
        }

        refused.ShouldBeNull();
        _applications[0].RecipeKind.ShouldBe(published == null ? "build" : "dockerfile");
        _deploymentCommands.Single().ReleaseId.ShouldBe(555);
    }

    // The parts came after that version.
    [Fact]
    public async Task GoingBack_FromPartsToAVersionWithADockerfile_IsNoConflict()
    {
        GivenAnAppWithDockerfile("taken", parts: [Api, Worker]);
        GivenAReleaseWithDockerfile(Text);

        await Service().PublishAsync(Command(), CancellationToken.None);

        _deploymentCommands.Single().ReleaseId.ShouldBe(555);
    }

    // The same words are no reason to publish the files again as another version, whatever editor wrote them.
    [Fact]
    public async Task TheSameTextWithOtherLineEnds_IsTheSame()
    {
        GivenAnAppWithDockerfile("one");
        GivenAReleaseWithDockerfile(Text);

        await Service().PublishAsync(WithDockerfile(Text.Replace("\n", "\r\n")), CancellationToken.None);

        _deploymentCommands.Single().ReleaseId.ShouldBe(555);
    }

    [Theory]
    [InlineData("one", true)]
    [InlineData("other", false)]
    [InlineData("", false)]
    [InlineData(null, true)]
    public async Task StepsChangedByHand_ThatStay_KeepTheirDockerfile(string given, bool published)
    {
        GivenAnAppOf1917(ByHand, kept: true);
        var app = await _data.Object.FindByPackageAsync(SpaceId, "Acme.Web", CancellationToken.None);
        app.Json = (PublishedProjectMarker.TryParse(app.Json) with { DockerfileSha256 = ShaOf(Text) }).ToJson();
        _data.Setup(d => d.OwnedActionPropertyValuesAsync(77, null, SpecialVariables.Publishing.AppDockerfile, It.IsAny<CancellationToken>())).ReturnsAsync([DockerfileOfApp.Write(Text)]);

        var refused = await Record.ExceptionAsync(() => Service().PublishAsync(WithDockerfile(TextOf(given), "dockerfile"), CancellationToken.None));

        if (published) refused.ShouldBeNull();
        else refused.ShouldBeOfType<RecipeInputInvalidException>().ShouldSatisfyAllConditions(r => r.Input.ShouldBe("dockerfile"), r => r.Reason.ShouldContain("let Squid make the steps again"));
    }

    [Fact]
    public async Task ThePreview_ShowsTheWholeText_AndThatOneIsTakenAwayOrNotUsed()
    {
        GivenAnAppWithDockerfile("one", StaticOnly());

        (await Service().PreviewAsync(WithDockerfile(OtherText), CancellationToken.None)).ShouldSatisfyAllConditions(
            p => p.Build.Kind.ShouldBe(BuildDescriptionKinds.Dockerfile),
            p => p.Build.Dockerfile.ShouldBe(OtherText),
            p => p.Build.DockerfileSha256.ShouldBe(ShaOf(OtherText)),
            p => p.Build.UsesOwnDockerfile.ShouldBeFalse(),
            p => p.TakesDockerfileAway.ShouldBeFalse(),
            p => p.LeavesDockerfileUnused.ShouldBeFalse(),
            p => p.Steps.Single(s => s.Properties.ContainsKey(SpecialVariables.Publishing.AppDockerfile)).Properties[SpecialVariables.Publishing.AppDockerfile].ShouldBe("(set)"));
        (await Service().PreviewAsync(WithDockerfile(""), CancellationToken.None)).ShouldSatisfyAllConditions(p => p.TakesDockerfileAway.ShouldBeTrue(), p => p.Build.ShouldBeNull(), p => p.RecipeKind.ShouldBe("static-site"));
        (await Service().PreviewAsync(Command("static-site"), CancellationToken.None)).LeavesDockerfileUnused.ShouldBeTrue();
    }

    // Values of the project's .env files get into what is built, as with a Dockerfile Squid writes. One the project brings is built as it always was.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ValuesThatLookPrivate_AreAskedAbout_WhereTheGivenOneIsBuilt(bool ownDockerfile, bool asked)
    {
        GivenAnAppWithDockerfile("one", ownDockerfile ? DockerfileOnly() : Facts());
        var package = _publicValues.Package("Acme.Web", (".env", "VITE_KEY=sk_live_abc123def456"));
        (package.SpaceId, package.FeedId, package.Version, package.Facts) = (SpaceId, FeedId, "1.2.3", PackageFactsJson.Serialize(ownDockerfile ? DockerfileOnly() : Facts()));
        _packages.Setup(p => p.GetAsync(FeedId, "Acme.Web", "1.2.3", It.IsAny<CancellationToken>())).ReturnsAsync(package);

        var refused = await Record.ExceptionAsync(() => Service().PublishAsync(Command(), CancellationToken.None));

        if (asked) refused.ShouldBeOfType<PublicValuesNotConfirmedException>();
        else refused.ShouldBeNull();
    }
}
