using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.AppVariables;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Parts;
using Squid.Core.Services.Publishing.Recipes.StaticSite;
using Squid.Message.Commands.Publishing;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.Publishing;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.UnitTests.Services.Publishing;

public partial class PublishServiceTests
{
    private static readonly AppPart Api = new() { Name = "api", Port = 8080, Public = true };
    private static readonly AppPart Worker = new() { Name = "worker", Command = "work" };

    private readonly List<IDeployRecipe> _moreRecipes = [];

    /// <summary>The Dockerfile recipe as it will be once it can run parts.</summary>
    private sealed class PartsRecipe : IDeployRecipe
    {
        private readonly Squid.Core.Services.Publishing.Recipes.Dockerfile.DockerfileRecipe _inner = new();

        public RecipeRenderContext Rendered { get; private set; }

        public string Kind => "with-parts";

        public RecipeDeclaration Declaration { get; } = new() { ActionTypes = ["Squid.Script"], TargetKinds = Enum.GetValues<Squid.Message.Enums.Deployments.ActionTargetKind>(), RunsParts = true, PassesVariables = true };

        public RecipeMatch Match(PackageFacts facts) => new() { Score = 10 };

        public Task<DeploymentPlan> RenderAsync(RecipeRenderContext context, CancellationToken ct)
        {
            Rendered = context;

            return _inner.RenderAsync(context, ct);
        }
    }

    private PartsRecipe GivenAnApp(IReadOnlyList<AppPart> parts, bool exists = true)
    {
        var recipe = new PartsRecipe();
        _moreRecipes.Add(recipe);
        StoredPackage(DockerfileOnly());
        PreviewsAsANewProject();
        _channels.Setup(c => c.GetDefaultChannelByProjectIdAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(new Channel { Id = 70 });

        if (exists) _data.Setup(d => d.FindByPackageAsync(SpaceId, "Acme.Web", It.IsAny<CancellationToken>())).ReturnsAsync(new Project { Id = 7, SpaceId = SpaceId, Json = new PublishedProjectMarker("Acme.Web", recipe.Kind, "h") { Parts = parts }.ToJson() });

        return recipe;
    }

    private static PublishPackageCommand WithParts(List<AppPart> parts, string recipe = "with-parts")
    {
        var command = Command(recipe);
        command.Parts = parts;

        return command;
    }

    // had, given → what it is published with. "none": never had parts, so nothing about the app may change.
    [Theory]
    [InlineData(null, null, null)]
    [InlineData(null, "", null)]
    [InlineData(null, "api worker", "api worker")]
    [InlineData("api worker", null, "api worker")]
    [InlineData("api worker", "", "")]
    [InlineData("", null, "")]
    [InlineData("", "", "")]
    public async Task TheParts_AreThoseGiven_ElseThoseTheAppHas(string had, string given, string published)
    {
        var recipe = GivenAnApp(Parts(had));

        await Service().PublishAsync(WithParts(Parts(given)), CancellationToken.None);

        (_applications.Single().Parts is { } parts ? string.Join(' ', parts.Select(p => p.Name)) : null).ShouldBe(published);
        recipe.Rendered.Parts.ShouldBe(_applications.Single().Parts);
    }

    private static List<AppPart> Parts(string names) => names?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(n => n == "api" ? Api : new AppPart { Name = n, Command = "work" }).ToList();

    [Theory]
    [InlineData(false, "choose the recipe dockerfile, or leave the parts out to publish it as one program")]
    [InlineData(true, "choose the recipe dockerfile")]
    public async Task ARecipeThatCannotRunParts_RefusesThem_AndSaysWhatToDo(bool had, string help)
    {
        GivenAnApp(had ? [Api, Worker] : null);
        _moreRecipes.Clear();

        var command = WithParts(had ? null : [Api, Worker], StaticSiteRecipe.RecipeKind);
        var refused = await Should.ThrowAsync<RecipeInputInvalidException>(() => Service().PublishAsync(command, CancellationToken.None));

        refused.Input.ShouldBe("parts");
        refused.Reason.ShouldEndWith(help);
        (await Should.ThrowAsync<RecipeInputInvalidException>(() => Service().PreviewAsync(command, CancellationToken.None))).Reason.ShouldBe(refused.Reason);
        _applications.ShouldBeEmpty();
    }

    // The files alone would be a site; the parts were asked for in words.
    [Fact]
    public async Task WithParts_AndNoRecipeNamed_OneThatRunsThemIsChosen()
    {
        StoredPackage(Facts((PackageFactKeys.MarkerIndexHtml, "true"), (PackageFactKeys.MarkerIndexHtmlDir, ".")));
        PreviewsAsANewProject();

        await Service().PublishAsync(WithParts([Api, Worker], null), CancellationToken.None);

        _applications.Single().RecipeKind.ShouldBe("dockerfile");
    }

    private void GivenAReleaseWithParts(string parts)
    {
        var action = new DeploymentActionSnapshotDataDto { Properties = { [SpecialVariables.Action.ScriptBody] = $"{AppVariableNames.Prefix} {(parts == null ? "" : AppVariableNames.PartPrefix)}" } };

        if (parts != null) action.Properties[PartsJson.Property] = PartsJson.Write(Parts(parts));

        _releaseData.Setup(r => r.GetReleaseByVersionAsync(7, 70, "1.2.3", It.IsAny<CancellationToken>())).ReturnsAsync(new ReleaseEntity { Id = 555, Version = "1.2.3", ProjectDeploymentProcessSnapshotId = ProcessSnapshotId });
        _snapshots.Setup(s => s.LoadProcessSnapshotAsync(ProcessSnapshotId, It.IsAny<CancellationToken>())).ReturnsAsync(new DeploymentProcessSnapshotDto { Data = new DeploymentProcessSnapshotDataDto { StepSnapshots = [new DeploymentStepSnapshotDataDto { ActionSnapshots = [action] }] } });
    }

    // given, those of the release (null: from before the parts), whether parts may run there → what it is prepared with, or null when it is refused. The app itself has api and worker.
    [Theory]
    [InlineData("api mailer", "api mailer", false, "api mailer")]
    [InlineData("api worker", "api mailer", false, null)]
    [InlineData("api worker", null, false, null)]
    [InlineData("api worker", "", false, null)]
    [InlineData("", "", false, "")]
    [InlineData("", null, false, "")]
    [InlineData("", null, true, null)]
    [InlineData("", "api worker", false, null)]
    [InlineData(null, "api mailer", false, "api mailer")]
    [InlineData(null, "", false, "")]
    [InlineData(null, null, false, "")]
    [InlineData(null, null, true, null)]
    public async Task AVersionWithARelease_IsTheAppItWas_OrIsRefused(string given, string released, bool partsRun, string published)
    {
        var recipe = GivenAnApp([Api, Worker]);
        _previewed = new PlanApplicationPreview { ProjectId = 7, ChannelId = 70, ProjectName = "Acme Web", Process = PublishProcessChange.Keep, Plan = new DeploymentPlan() };
        GivenAReleaseWithParts(released);
        if (partsRun) _partsLeftAloneOn = ["web-01"];

        var refused = await Record.ExceptionAsync(() => Service().PublishAsync(WithParts(Parts(given)), CancellationToken.None));
        var preview = await Record.ExceptionAsync(() => Service().PreviewAsync(WithParts(Parts(given)), CancellationToken.None));

        preview?.Message.ShouldBe(refused?.Message);
        (preview == null).ShouldBe(refused == null);

        if (published != null)
        {
            refused.ShouldBeNull();
            string.Join(' ', recipe.Rendered.Parts.Select(p => p.Name)).ShouldBe(published);
        }
        else
        {
            refused.ShouldBeOfType<ReleaseWithoutSettingsException>().ShouldSatisfyAllConditions(r => r.Missing.ShouldBe(ReleaseSettings.Parts), r => r.Input.ShouldBe("parts"), r => r.Reason.ShouldContain("as a new version"));
            string.Join(' ', recipe.Rendered.Parts.Select(p => p.Name)).ShouldBe(given ?? "api worker", "a refused one is published as a new version, and was checked as that");
            _deploymentCommands.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task AnAppThatNeverHadParts_HasNoneWhenItGoesBack()
    {
        var recipe = GivenAnApp(null);
        GivenAReleaseWithParts(null);

        await Service().PublishAsync(WithParts(null), CancellationToken.None);

        recipe.Rendered.Parts.ShouldBeNull();
    }

    // The release has api and mailer, the app now api and worker. Prefixes: what is stored here for the app and the release's parts.
    [Theory]
    [InlineData("api mailer", "Env PartEnv", null, AppVariableChange.Keep, true)]
    [InlineData("api mailer", "", "worker", AppVariableChange.Keep, true)]         // sent back as it is
    [InlineData("api mailer", "", "worker", AppVariableChange.Remove, true)]
    [InlineData("api mailer", "PartEnv", "worker", AppVariableChange.Set, false)]
    [InlineData("api mailer", "PartEnv", "worker", AppVariableChange.Generate, false)]
    [InlineData("api mailer", "PartEnv", "mailer", AppVariableChange.Set, true)]
    [InlineData(null, "Env", null, AppVariableChange.Keep, true)]
    [InlineData(null, "PartEnv", "worker", AppVariableChange.Set, false)]
    [InlineData("old steps", "Env PartEnv", null, AppVariableChange.Keep, false)]   // its steps pass on only the app's
    public async Task AVersionWithARelease_IsRefused_WhenItWouldLeaveOutAVariable(string released, string stored, string part, AppVariableChange change, bool goes)
    {
        GivenAnApp([Api, Worker]);
        GivenAReleaseWithParts(released == "old steps" ? null : released);
        _variables = new() { HasAny = stored != "", HasAnyInEnvironment = stored != "", PrefixesInEnvironment = stored.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(p => $"Squid.Publish.{p}.").ToList(), Variables = part == null ? [] : [new("KEY", change, true, "v") { Part = part }] };

        var refused = await Record.ExceptionAsync(() => Service().PublishAsync(WithParts(null), CancellationToken.None));

        if (goes) refused.ShouldBeNull();
        else refused.ShouldBeOfType<ReleaseWithoutSettingsException>().Missing.ShouldBe(ReleaseSettings.Variables);

        string.Join(' ', _variableTarget.PartsElsewhere).ShouldBe("api worker", "a variable for a part the app has now is no mistake");
    }

    [Fact]
    public async Task ThePreview_OfAVersionWithARelease_RefusesOtherPartsToo()
    {
        GivenAnApp([Api, Worker]);
        _previewed = new PlanApplicationPreview { ProjectId = 7, ChannelId = 70, ProjectName = "Acme Web", Process = PublishProcessChange.Rebuild, Plan = new DeploymentPlan() };
        GivenAReleaseWithParts("api worker");

        (await Should.ThrowAsync<RecipeInputInvalidException>(() => Service().PreviewAsync(WithParts([]), CancellationToken.None))).Reason.ShouldContain("Upload the app again as a new version");
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData(null, "api worker", "api Add, worker Add")]
    [InlineData("api worker", null, "api Keep, worker Keep")]
    [InlineData("api worker", "api mailer", "api Keep, mailer Add, worker Remove")]
    [InlineData("api worker", "", "api Remove, worker Remove")]
    [InlineData("", null, "")]
    public async Task ThePreview_SaysWhatBecomesOfEachPart(string had, string given, string shown)
    {
        GivenAnApp(Parts(had));

        var preview = await Service().PreviewAsync(WithParts(Parts(given)), CancellationToken.None);

        (preview.Parts == null ? null : string.Join(", ", preview.Parts.Select(p => $"{p.Name} {p.Change}"))).ShouldBe(shown);
    }

    // had, given → the parts whose variables may be given, and those that are new
    [Theory]
    [InlineData("api worker", "api mailer", "api mailer", "mailer")]
    [InlineData("api worker", null, "api worker", "")]
    [InlineData("", "api worker", "api worker", "api worker")]
    [InlineData("api worker", "", "", "")]
    [InlineData(null, null, "", "")]
    public async Task TheVariables_ArePlannedForThePartsTheAppWillHave(string had, string given, string parts, string added)
    {
        GivenAnApp(Parts(had));

        await Service().PreviewAsync(WithParts(Parts(given)), CancellationToken.None);

        string.Join(' ', _variableTarget.Parts).ShouldBe(parts);
        string.Join(' ', _variableTarget.NewParts).ShouldBe(added);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePreview_ShowsWhatIsStoredForParts_OnlyWhenThereIsSome(bool some)
    {
        GivenAnApp([Api, Worker]);
        _variables = new() { Variables = [new("A", AppVariableChange.Keep, true, null) { Part = "worker" }], StoredForParts = some ? [new() { Part = "worker", Name = "TOKEN", Used = true }] : [] };

        var preview = await Service().PreviewAsync(WithParts(null), CancellationToken.None);

        preview.Variables.Single().Part.ShouldBe("worker");
        preview.StoredPartVariables?.Single().Name.ShouldBe("TOKEN");
        (preview.StoredPartVariables != null).ShouldBe(some);
    }

    [Fact]
    public async Task ThePreview_ShowsAChangedPart_AsItWasAndAsItWillBe()
    {
        GivenAnApp([Api, Worker]);

        var preview = await Service().PreviewAsync(WithParts([Api, Worker with { Command = "work --all" }]), CancellationToken.None);

        var worker = preview.Parts.Single(p => p.Name == "worker");

        (worker.Change, worker.Before.Command, worker.Now.Command).ShouldBe((AppPartChange.Change, "work", "work --all"));
    }
}
