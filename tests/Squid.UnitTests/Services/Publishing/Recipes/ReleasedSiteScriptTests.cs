using System.IO;
using System.Linq;
using Squid.Core.Extensions;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Pipeline.Phases;
using Squid.Core.Services.Publishing.Recipes.StaticSite;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.UnitTests.Services.Publishing.OwnSteps;

namespace Squid.UnitTests.Services.Publishing.Recipes;

/// <summary>A static site of a release an earlier Squid made is served as a new version is, and nothing else of any release is touched.</summary>
public class ReleasedSiteScriptTests
{
    private const string Owned = "Squid.Publish.Owned";

    private readonly Mock<IDeploymentLifecycle> _lifecycle = new();
    private readonly List<DeploymentLifecycleEvent> _said = [];

    public ReleasedSiteScriptTests()
    {
        _lifecycle.Setup(l => l.EmitAsync(It.IsAny<DeploymentLifecycleEvent>(), It.IsAny<CancellationToken>())).Callback((DeploymentLifecycleEvent e, CancellationToken _) => _said.Add(e)).Returns(Task.CompletedTask);
    }

    [Theory]
    [InlineData("1.9.11")]
    [InlineData("1.9.17")]
    public async Task OnlyTheLineThatStartsTheServer_IsExchanged(string squid)
    {
        var stored = Stored(squid);
        var sent = (await RunAsync(ProcessWith(stored))).Single();
        var before = stored.Split('\n');
        var at = Array.IndexOf(before, ReleasedSiteScript.EarlierStart);
        var added = sent.Split('\n').Length - before.Length;

        at.ShouldBeGreaterThan(0);
        sent.Split('\n')[..at].ShouldBe(before[..at]);
        sent.Split('\n')[(at + added + 1)..].ShouldBe(before[(at + 1)..]);
        sent.ShouldNotContain("SERVE_SITE", Case.Sensitive, "an earlier script does not have it");
        _said.ShouldHaveSingleItem().ShouldBeOfType<ActionPreparationNoteEvent>().Context.Message.ShouldContain("made by an earlier version of Squid");
    }

    // Everything from the shell to the web server is what the recipe has: a change there that this did not follow would leave the two apart.
    [Fact]
    public async Task WhatItIsExchangedFor_IsTheRecipesOwn()
    {
        var recipe = await CurrentAsync();
        var sent = ReleasedSiteScript.Exchange(ReleasedSiteScript.EarlierStart);
        var program = sent[(sent.IndexOf('\'') + 1)..sent.LastIndexOf('\'')];

        program.ShouldNotContain("'");
        program.ShouldContain("exec caddy file-server --root /srv");
        foreach (var line in program.Split('\n')) recipe.ShouldContain(line);
        sent.Replace($"'{program}'", "\"$SERVE_SITE\"").ShouldBe(recipe.Split('\n').Single(l => l.Contains("\"$SERVE_SITE\"")));
    }

    // The deployment fills in variables after this.
    [Theory]
    [InlineData("#{")]
    [InlineData("{{")]
    public void WhatItIsExchangedFor_HoldsNothingThatReadsAsAVariable(string opening) => ReleasedSiteScript.Exchange(ReleasedSiteScript.EarlierStart).ShouldNotContain(opening);

    [Fact]
    public async Task TheRelease_StaysAsItIs()
    {
        var process = ProcessWith(Stored("1.9.17"));

        await RunAsync(process);

        ScriptsOf(process).ShouldBe([Stored("1.9.17")]);
    }

    [Fact]
    public async Task AVersionMadeNow_IsLeftAsItIs_AndNothingIsSaid()
    {
        var script = await CurrentAsync();

        (await RunAsync(ProcessWith(script))).ShouldBe([script]);
        _said.ShouldBeEmpty();
    }

    // Steps a person keeps by hand are exchanged too, as long as this line is as it was made.
    [Fact]
    public async Task AScriptChangedElsewhere_IsExchanged_AndKeepsTheChange()
    {
        var sent = (await RunAsync(ProcessWith("echo mine\n" + Stored("1.9.17")))).Single();

        sent.ShouldStartWith("echo mine\n");
        sent.ShouldNotContain(ReleasedSiteScript.EarlierStart);
    }

    private static async Task<string> ChangedByHandAsync(string how) => how switch
    {
        "another option" => Stored("1.9.17").Replace("--root /srv", "--browse --root /srv"),
        "the line twice" => Stored("1.9.17").Replace(ReleasedSiteScript.EarlierStart, ReleasedSiteScript.EarlierStart + "\n" + ReleasedSiteScript.EarlierStart),
        "a longer line" => Stored("1.9.17").Replace(ReleasedSiteScript.EarlierStart, ReleasedSiteScript.EarlierStart + " "),
        "another server" => Stored("1.9.17").Replace(ReleasedSiteScript.EarlierStart, "    \"$IMAGE\" nginx \\"),
        "a new one that leaves nothing out" => (await CurrentAsync()).Replace("-exec rm -rf {} +", "-print"),
        "a new one that finds nothing" => (await CurrentAsync()).Replace("find . -mindepth 1", "find . -maxdepth 0"),
        _ => throw new ArgumentOutOfRangeException(nameof(how), how, null)
    };

    [Theory]
    [InlineData("another option")]
    [InlineData("the line twice")]
    [InlineData("a longer line")]
    [InlineData("another server")]
    [InlineData("a new one that leaves nothing out")]
    [InlineData("a new one that finds nothing")]
    public async Task AScriptThatServesTheSiteInAnotherWay_IsLeftAsItIs_AndTheLogSaysSo(string how)
    {
        var script = await ChangedByHandAsync(how);

        ((await RunAsync(ProcessWith(script))).Single() == script).ShouldBeTrue("the script has to stay as it is");
        _said.ShouldHaveSingleItem().ShouldBeOfType<ActionPreparationWarningEvent>().Context.Message.ShouldContain("changed by hand");
    }

    [Theory]
    [InlineData("the step of a person")]
    [InlineData("a step that is switched off")]
    [InlineData("an action that is switched off")]
    public async Task WhatPublishingDoesNotRun_IsNotTouched(string what)
    {
        var process = ProcessWith(Stored("1.9.17"));
        var step = process.StepSnapshots[1];

        if (what == "the step of a person") step.Properties.Remove(Owned);
        if (what == "a step that is switched off") step.IsDisabled = true;
        if (what == "an action that is switched off") step.ActionSnapshots.Single().IsDisabled = true;

        ((await RunAsync(process)).Single() == Stored("1.9.17")).ShouldBeTrue("the script has to stay as it is");
        _said.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("dockerfile")]
    [InlineData("dockerfile-three-roles")]
    [InlineData("kubernetes-containers")]
    public async Task AnotherKindOfApp_IsNotTouched(string sample)
    {
        var process = PublishedStepsSample.Read(sample).Process();

        (await RunAsync(process)).ShouldBe(ScriptsOf(process));
        _said.ShouldBeEmpty();
    }

    [Fact]
    public async Task ADeploymentWithoutSteps_Passes() => await Should.NotThrowAsync(() => Phase().ExecuteAsync(new DeploymentTaskContext(), CancellationToken.None));

    // After the steps are made from the snapshot and the log has begun, before anything is planned or sent.
    [Fact]
    public void ItRuns_BetweenTheStartOfTheLogAndTheFirstStep()
    {
        Phase().Order.ShouldBeGreaterThan(new AnnounceSetupPhase(_lifecycle.Object).Order);
        Phase().Order.ShouldBeLessThan(460, "the deployment is planned then");
    }

    private ServeReleasedSitesPhase Phase() => new(_lifecycle.Object);

    private async Task<List<string>> RunAsync(DeploymentProcessSnapshotDataDto process)
    {
        var steps = ProcessSnapshotStepConverter.Convert(new DeploymentProcessSnapshotDto { Data = process });

        await Phase().ExecuteAsync(new DeploymentTaskContext { Steps = steps }, CancellationToken.None);

        return steps.SelectMany(s => s.Actions).Select(a => a.GetProperty(SpecialVariables.Action.ScriptBody)).Where(s => s != null).ToList();
    }

    private static List<string> ScriptsOf(DeploymentProcessSnapshotDataDto process) => process.StepSnapshots.SelectMany(s => s.ActionSnapshots).Select(a => a.Properties.GetValueOrDefault(SpecialVariables.Action.ScriptBody)).Where(s => s != null).ToList();

    private static DeploymentProcessSnapshotDataDto ProcessWith(string script)
    {
        var process = PublishedStepsSample.Read("static-site").Process();

        process.StepSnapshots[1].ActionSnapshots.Single().Properties[SpecialVariables.Action.ScriptBody] = script;

        return process;
    }

    private static string Stored(string squid) => squid == "1.9.17"
        ? PublishedStepsSample.Read("static-site").Steps[1].Actions.Single().Properties[SpecialVariables.Action.ScriptBody]
        : File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "PublishedSteps", $"{squid}-static-site.sh"));

    private static async Task<string> CurrentAsync() => RecipeFacts.ScriptOf(await new StaticSiteRecipe().RenderAsync(RecipeFacts.Context(RecipeFacts.Of(RecipeFacts.Static(), RecipeFacts.StaticDir("."))), CancellationToken.None));
}
