using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.AppVariables;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.OwnSteps;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.Publishing;
using Squid.UnitTests.Services.Publishing.OwnSteps;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>What a publish says about steps a person changed in Deploy: they stay, are made again, or it is asked. The app is one a 1.9.17 published.</summary>
public partial class PublishServiceTests
{
    private const string BuildScript = "Squid.Action.Script.ScriptBody";

    private DeploymentProcessSnapshotDataDto _process;

    private void GivenAnAppOf1917(Action<DeploymentProcessSnapshotDataDto> change = null, bool kept = false, string recipe = "dockerfile", string stepSaysScripts = "False")
    {
        var published = PublishedStepsSample.Read(recipe);
        _process = published.Process();
        change?.Invoke(_process);

        StoredPackage(DockerfileOnly());
        GivenTheApp([stepSaysScripts]);
        _data.Setup(d => d.FindByPackageAsync(SpaceId, "Acme.Web", It.IsAny<CancellationToken>())).ReturnsAsync(new Project { Id = 7, SpaceId = SpaceId, DeploymentProcessId = 77, VariableSetId = 71, Json = (published.Marker with { KeepsSteps = kept }).ToJson() });
        _feeds.Setup(f => f.GetAsync(SpaceId, It.IsAny<CancellationToken>())).ReturnsAsync(new ExternalFeed { Id = PublishedStepsSample.FeedId });
        _packages.Setup(p => p.GetAsync(PublishedStepsSample.FeedId, "Acme.Web", "1.2.3", It.IsAny<CancellationToken>())).Returns(() => _packages.Object.GetAsync(FeedId, "Acme.Web", "1.2.3", CancellationToken.None));
        _snapshots.Setup(s => s.CaptureProjectProcessAsync(77, It.IsAny<CancellationToken>())).ReturnsAsync(() => _process);
        _releaseData.Setup(r => r.GetReleasesAsync(1, 1, 7, null, It.IsAny<CancellationToken>())).ReturnsAsync((0, []));
    }

    private static void ByHand(DeploymentProcessSnapshotDataDto process) => process.StepSnapshots[1].ActionSnapshots[0].Properties[BuildScript] += "\necho mine";

    private static Squid.Message.Commands.Publishing.PublishPackageCommand Answer(string steps, string sha = null)
    {
        var command = Command("dockerfile");
        (command.Steps, command.StepsSha256) = (steps, sha);
        return command;
    }

    private string Shown() => OwnStepsComparison.Sha256(OwnStepsReader.Of(_process));

    private async Task<PlanApplication> ApplicationOf(Squid.Message.Commands.Publishing.PublishPackageCommand command, PublishPlacement placement = null)
    {
        await Service().PublishAsync(command, placement, CancellationToken.None);

        return _applications.Single();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("keep")]
    [InlineData("replace")]
    public async Task StepsAsSquidMadeThem_AreNoQuestion_WhateverIsAnswered(string answer)
    {
        GivenAnAppOf1917();

        (await ApplicationOf(Answer(answer, new string('a', 64)))).ShouldSatisfyAllConditions(a => a.ChangedSteps.ShouldBeNull(), a => a.KeepSteps.ShouldBeFalse(), a => a.RebuildSteps.ShouldBeFalse());
    }

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(false, "keep", true)]
    [InlineData(true, null, true)]
    public async Task ChangedSteps_AreAskedAbout_UnlessTheyStay(bool keptBefore, string answer, bool kept)
    {
        GivenAnAppOf1917(ByHand, keptBefore);

        var application = await ApplicationOf(Answer(answer));

        application.KeepSteps.ShouldBe(kept);
        application.RebuildSteps.ShouldBeFalse();
        if (kept) application.ChangedSteps.ShouldBeNull();
        else application.ChangedSteps.ShouldSatisfyAllConditions(c => c.Names.ShouldBe(["Deploy package", "Build and run"]), c => c.Sha256.ShouldBe(Shown()), c => c.Question.ShouldBe(StepsQuestion.KeepOrReplace));
    }

    [Theory]
    [InlineData(true, true, false, null)]
    [InlineData(true, true, true, null)]
    [InlineData(true, false, false, StepsQuestion.NeedsAPerson)]
    [InlineData(false, true, false, StepsQuestion.ChangedSince)]
    [InlineData(false, false, false, StepsQuestion.ChangedSince)]
    public async Task Replacing_NeedsAPerson_AndTheStepsTheyWereShown(bool asShown, bool isPerson, bool keptBefore, StepsQuestion? refused)
    {
        GivenAnAppOf1917(ByHand, keptBefore);
        _person.Setup(p => p.IsThere).Returns(isPerson);
        var command = Answer("replace", asShown ? Shown().ToUpperInvariant() : new string('a', 64));

        if (refused is { } question)
        {
            (await Should.ThrowAsync<StepsChangedByHandException>(() => Service().PublishAsync(command, CancellationToken.None))).Steps.ShouldSatisfyAllConditions(s => s.Question.ShouldBe(question), s => s.Sha256.ShouldBe(Shown()));
            _applications.ShouldBeEmpty();
        }
        else (await ApplicationOf(command)).ShouldSatisfyAllConditions(a => a.RebuildSteps.ShouldBeTrue(), a => a.KeepSteps.ShouldBeFalse(), a => a.ChangedSteps.ShouldBeNull());
    }

    // An agent may prepare the plan that says it; the plan then waits for a person.
    [Theory]
    [InlineData("replace")]
    [InlineData("keep")]
    public async Task APreview_ShowsTheAnswer_WhoeverAsks(string answer)
    {
        GivenAnAppOf1917(ByHand);
        PreviewsAsANewProject();

        var preview = await Service().PreviewAsync(Answer(answer, answer == "replace" ? Shown() : null), CancellationToken.None);

        preview.ChangedSteps.ShouldSatisfyAllConditions(c => c.Names.ShouldBe(["Deploy package", "Build and run"]), c => c.Answer.ShouldBe(answer));
    }

    [Fact]
    public async Task APreviewOfReplacing_OtherStepsThanShown_IsRefused()
    {
        GivenAnAppOf1917(ByHand);

        (await Should.ThrowAsync<StepsChangedByHandException>(() => Service().PreviewAsync(Answer("replace", new string('a', 64)), CancellationToken.None))).Steps.Question.ShouldBe(StepsQuestion.ChangedSince);
    }

    // Kept for a static site; this version is one with a Dockerfile.
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "keep")]
    public async Task KeptSteps_AreAskedAboutAgain_WhenTheVersionNeedsOthers(bool keptBefore, string answer)
    {
        GivenAnAppOf1917(ByHand, keptBefore, "static-site");

        (await ApplicationOf(Answer(answer))).ShouldSatisfyAllConditions(a => a.KeepSteps.ShouldBeFalse(), a => a.ChangedSteps.Question.ShouldBe(StepsQuestion.OtherRecipe));
    }

    [Theory]
    [InlineData("other package")]
    [InlineData("action disabled")]
    [InlineData("step disabled")]
    [InlineData("deleted")]
    public async Task StepsThatNoLongerDeployThePackage_CannotStay(string how)
    {
        GivenAnAppOf1917(p =>
        {
            if (how == "other package") p.StepSnapshots[0].ActionSnapshots[0].Properties[SpecialVariables.Action.PackageId] = "Other";
            if (how == "action disabled") p.StepSnapshots[0].ActionSnapshots[0].IsDisabled = true;
            if (how == "step disabled") p.StepSnapshots[0].IsDisabled = true;
            if (how == "deleted") p.StepSnapshots.Clear();
        });

        (await Should.ThrowAsync<StepsChangedByHandException>(() => Service().PublishAsync(Answer("keep"), CancellationToken.None))).Steps.Question.ShouldBe(StepsQuestion.NoPackage);
        _applications.ShouldBeEmpty();
    }

    [Fact]
    public async Task ThereMustBeStepsToKeep_AlsoWhereNoneDeploysThePackage()
    {
        GivenAnAppOf1917(p => p.StepSnapshots.Clear(), recipe: "kubernetes-containers");
        var command = Answer("keep");
        (command.RecipeKind, command.Inputs) = ("kubernetes-containers", new() { ["image"] = "nginx:1" });

        (await Should.ThrowAsync<StepsChangedByHandException>(() => Service().PublishAsync(command, CancellationToken.None))).Steps.Question.ShouldBe(StepsQuestion.NoPackage);
        _applications.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AVariableThatKeptStepsDoNotPass_IsRefused(bool passed)
    {
        GivenAnAppOf1917(p => { ByHand(p); if (passed) p.StepSnapshots[1].ActionSnapshots[0].Properties[SpecialVariables.Action.ScriptVariablesFilePrefix] = AppVariableNames.Prefix; });
        _variables = OneSecret();

        if (passed) (await ApplicationOf(Answer("keep"))).KeepSteps.ShouldBeTrue();
        else (await Should.ThrowAsync<RecipeInputInvalidException>(() => Service().PublishAsync(Answer("keep"), CancellationToken.None))).ShouldSatisfyAllConditions(e => e.Input.ShouldBe("variables"), e => e.Message.ShouldContain("changed by hand"), _ => _applications.ShouldBeEmpty());
    }

    // Both are needed only where both are there: a step that passes on the one says nothing of the other.
    [Theory]
    [InlineData("part", "app part", false)]
    [InlineData("part", "part", false)]
    [InlineData("part", "app", true)]
    [InlineData("app part", "part", true)]
    [InlineData("app part", "app part", false)]
    [InlineData("", "", false)]
    public async Task AVariableOfAPart_NeedsAStepThatPassesThoseOn(string has, string passes, bool refused)
    {
        List<string> Prefixes(string of) => of.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(o => o == "app" ? AppVariableNames.Prefix : AppVariableNames.PartPrefix).ToList();

        GivenAnAppOf1917(p => { ByHand(p); p.StepSnapshots[1].ActionSnapshots[0].Properties["Mine"] = string.Join(' ', Prefixes(passes)); });
        _variables = new() { HasAny = has != "", HasAnyInEnvironment = has != "", PrefixesInEnvironment = Prefixes(has) };

        if (refused) (await Should.ThrowAsync<RecipeInputInvalidException>(() => Service().PublishAsync(Answer("keep"), CancellationToken.None))).Input.ShouldBe("variables");
        else (await ApplicationOf(Answer("keep"))).KeepSteps.ShouldBeTrue();
    }

    // Squid does not write kept steps, so other parts would be stored and never run.
    [Theory]
    [InlineData("keep", false, null, false)]
    [InlineData("keep", false, "api worker", false)]
    [InlineData("keep", false, "api other", true)]
    [InlineData("keep", false, "", true)]
    [InlineData(null, true, "api other", true)]
    [InlineData("replace", false, "api other", false)]
    public async Task OtherParts_AreRefusedWithKeptSteps(string answer, bool keptBefore, string given, bool refused)
    {
        var recipe = GivenAnApp(null, exists: false);
        GivenAnAppOf1917(ByHand, keptBefore);
        var marker = PublishedStepsSample.Read("dockerfile").Marker with { Recipe = recipe.Kind, KeepsSteps = keptBefore, Parts = Parts("api worker") };
        _data.Setup(d => d.FindByPackageAsync(SpaceId, "Acme.Web", It.IsAny<CancellationToken>())).ReturnsAsync(new Project { Id = 7, SpaceId = SpaceId, DeploymentProcessId = 77, VariableSetId = 71, Json = marker.ToJson() });
        _person.Setup(p => p.IsThere).Returns(true);
        var command = WithParts(Parts(given));
        (command.Steps, command.StepsSha256) = (answer, answer == "replace" ? Shown() : null);

        if (refused) (await Should.ThrowAsync<RecipeInputInvalidException>(() => Service().PublishAsync(command, CancellationToken.None))).ShouldSatisfyAllConditions(e => e.Input.ShouldBe("parts"), e => e.Message.ShouldContain("changed by hand"), _ => _applications.ShouldBeEmpty());
        else (await ApplicationOf(command)).KeepSteps.ShouldBe(answer == "keep");
    }

    // The value is stored for the environment, but a script that lost it would go on without a word.
    [Theory]
    [InlineData(true, "9090", null, false)]
    [InlineData(false, "9090", null, true)]
    [InlineData(false, "9090", "9090", false)]
    [InlineData(false, "9090", "8080", true)]
    [InlineData(false, "auto", null, false)]
    public async Task AValueThatKeptStepsDoNotUse_IsRefusedByName_WhenItIsNew(bool used, string port, string stored, bool refused)
    {
        GivenAnAppOf1917(p => { ByHand(p); if (!used) p.StepSnapshots[1].ActionSnapshots[0].Properties[BuildScript] = "docker run app"; });
        _data.Setup(d => d.FindEnvironmentVariableValueAsync(71, "Squid.Publish.Input.hostPort", 5, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        var command = Answer("keep");
        command.Inputs = new() { ["hostPort"] = port };

        if (refused) (await Should.ThrowAsync<RecipeInputInvalidException>(() => Service().PublishAsync(command, CancellationToken.None))).Input.ShouldBe("hostPort");
        else (await ApplicationOf(command, port == PlanInputs.AutomaticPort ? new PublishPlacement([41]) : null)).KeepSteps.ShouldBeTrue();
    }

    // In kept steps True was chosen on purpose. One that says nothing is asked about, and gets the word and nothing else.
    [Theory]
    [InlineData("True", false, false)]
    [InlineData("False", false, false)]
    [InlineData(null, true, false)]
    [InlineData("not a word", true, false)]
    [InlineData(null, true, true)]
    public async Task ScriptsInKeptSteps_AreAskedAbout_OnlyWhenTheStepDoesNotSay(string stepSays, bool asked, bool agreed)
    {
        GivenAnAppOf1917(ByHand, stepSaysScripts: stepSays);
        StoredPackage(WithScripts("PreDeploy.sh", DockerfileOnly()));
        var command = Answer("keep");
        command.WithoutPackageScripts = agreed;

        if (asked && !agreed) await Should.ThrowAsync<PackageScriptsNotRunException>(() => Service().PublishAsync(command, CancellationToken.None));
        else (await ApplicationOf(command)).KeepSteps.ShouldBeTrue();

        _data.Verify(d => d.LeavePackageScriptsOutAsync(77, It.IsAny<CancellationToken>()), Times.Exactly(asked && agreed ? 1 : 0));
    }

    // Agreeing to go without the scripts makes the steps again, and must not lose what a person changed that way.
    [Fact]
    public async Task AgreeingToTheScripts_DoesNotAnswerForTheSteps()
    {
        GivenAnAppOf1917(ByHand, stepSaysScripts: null);
        StoredPackage(WithScripts("PreDeploy.sh", DockerfileOnly()));
        var command = Answer(null);
        command.WithoutPackageScripts = true;

        await Should.ThrowAsync<StepsChangedByHandException>(() => Service().PublishAsync(command, CancellationToken.None));
        _applications.ShouldBeEmpty();
    }

    [Fact]
    public async Task AVersionThatHasARelease_IsNoQuestionOfTheStepsThereAreNow()
    {
        GivenAnAppOf1917(ByHand);
        _releaseData.Setup(r => r.GetReleaseByVersionAsync(7, 70, "1.2.3", It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseEntity { Id = 555, Version = "1.2.3" });

        (await ApplicationOf(Answer("replace", new string('a', 64)))).ShouldSatisfyAllConditions(a => a.ChangedSteps.ShouldBeNull(), a => a.KeepSteps.ShouldBeFalse(), a => a.RebuildSteps.ShouldBeFalse());
        _snapshots.Verify(s => s.CaptureProjectProcessAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true, "1.2.2")]
    [InlineData(false, null)]
    public async Task TheNewestVersion_IsNamed_OnlyWhenItStillHasTheseSteps(bool hasThem, string named)
    {
        GivenAnAppOf1917(ByHand);
        var released = PublishedStepsSample.Read("dockerfile").Process();
        if (hasThem) ByHand(released);
        _releaseData.Setup(r => r.GetReleasesAsync(1, 1, 7, null, It.IsAny<CancellationToken>())).ReturnsAsync((1, [new ReleaseEntity { Id = 554, Version = "1.2.2", ProjectDeploymentProcessSnapshotId = 90 }]));
        _snapshots.Setup(s => s.LoadProcessSnapshotAsync(90, It.IsAny<CancellationToken>())).ReturnsAsync(new DeploymentProcessSnapshotDto { Data = released });

        (await ApplicationOf(Answer(null))).ChangedSteps.VersionWithThem.ShouldBe(named);
    }
}
