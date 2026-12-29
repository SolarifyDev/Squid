using System.Linq;
using Shouldly;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.Publishing.Databases;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;
using Xunit;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>Deleting an app's database with the script a server gets. Fidelity tier: HIGH, see <see cref="PublishRecipeDockerTest"/>. What it must not delete matters more than what it deletes.</summary>
[Trait("Category", "PublishRecipeDockerE2E")]
public class PublishDatabaseDeleteDockerE2ETests : PublishDatabaseDockerTest
{
    private static Task<(ScriptRun Run, ParsedServiceMessage Answer)> DeleteAsync(PublishedApp app, string before = "") => RunScriptAsync(app, DatabaseOnServer.DeleteScript(VolumeOf(app)), before);

    private static void ShouldBeInUseBy((ScriptRun Run, ParsedServiceMessage Answer) result, params string[] names)
    {
        ShouldBeRefused(result, AppDatabaseProblems.DatabaseInUse);
        result.Answer.GetAttribute("usedBy").Split('\n', StringSplitOptions.RemoveEmptyEntries).ShouldBe(names, ignoreOrder: true);
    }

    private static bool HasNetwork(PublishedApp app) => Docker("network", "inspect", app.ContainerName).ExitCode == 0;

    // Another app's names can begin with this one's.
    private static string[] OwnVolumes(PublishedApp app) => VolumesOf(app).Where(v => v.StartsWith(app.DatabaseContainer, StringComparison.Ordinal)).ToArray();

    private static void ShouldBeWhole(PublishedApp app)
    {
        app.IsRunning(app.DatabaseContainer).ShouldBeTrue();
        OwnVolumes(app).ShouldBe([$"{app.DatabaseContainer}-backups", $"{app.DatabaseContainer}-data"]);
        Sql(app, "select 1").ShouldBe("1");
    }

    private static void ShouldBeGone(PublishedApp app)
    {
        app.ContainersOf().ShouldNotContain(app.DatabaseContainer);
        OwnVolumes(app).ShouldBeEmpty();
    }

    // The variables go with the database, as publishing does it. The test still has to clean up.
    private static async Task PublishWithoutDatabaseAsync(PublishedApp app, (string Path, string Content)[] files)
    {
        (app.Database, app.Variables) = (null, null);
        var run = await app.DeployAsync(new DockerfileRecipe(), files, "2.0.0");
        app.Database = AppDatabaseKinds.PostgreSql;

        run.ExitCode.ShouldBe(0, run.Describe("the version without a database"));
    }

    private static (string Path, string Content)[] AppWithoutDatabase() => [("app/Dockerfile", $"FROM {Client}\nCOPY --chmod=755 answer /answer\nEXPOSE 8080\nENTRYPOINT []\nCMD {Shell("echo none > /shown; exec nc -lk -p 8080 -e /answer")}\n"), ("app/answer", Answer)];

    [Fact]
    public async Task WhileTheAppHasIt_AlsoAStoppedOne_ItStays_AndThenAllOfItGoes()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        using var neighbour = NewApp();
        (neighbour.PackageId, neighbour.ProjectId, neighbour.EnvironmentId) = (app.PackageId, app.ProjectId, app.EnvironmentId * 10 + 1);
        await MadeAsync(app);
        await MadeAsync(neighbour);
        (await app.DeployAsync(new DockerfileRecipe(), App())).ExitCode.ShouldBe(0);

        ShouldBeInUseBy(await DeleteAsync(app), app.ContainerName);
        Docker("stop", "-t", "1", app.ContainerName).ExitCode.ShouldBe(0);
        ShouldBeInUseBy(await DeleteAsync(app), app.ContainerName);
        ShouldBeWhole(app);

        await PublishWithoutDatabaseAsync(app, AppWithoutDatabase());
        var started = StartOf(app.ContainerName);
        ShouldBeDone(await DeleteAsync(app));

        ShouldBeGone(app);
        HasNetwork(app).ShouldBeFalse("Docker has only so many of them");
        StartOf(app.ContainerName).ShouldBe(started);
        ShouldBeWhole(neighbour);

        ShouldBeDone(await DeleteAsync(app));
        ShouldBeWhole(neighbour);
    }

    // The parts are always on its network, so only what they were given tells.
    [Fact]
    public async Task ThePartsOfAnApp_CountOnlyWhenTheyWereGivenItsAddress()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        app.Parts = [new AppPart { Name = "web", Public = true, Port = 8080 }, new AppPart { Name = "worker", Command = "sleep 600" }];
        await MadeAsync(app);
        (await app.DeployAsync(new DockerfileRecipe(), App())).ExitCode.ShouldBe(0);

        ShouldBeInUseBy(await DeleteAsync(app), app.ContainerName, app.PartContainer("worker"));
        ShouldBeWhole(app);

        await PublishWithoutDatabaseAsync(app, AppWithoutDatabase());
        ShouldBeDone(await DeleteAsync(app));

        ShouldBeGone(app);
        HasNetwork(app).ShouldBeTrue("the parts are on it");
        app.IsRunning(app.PartContainer("worker")).ShouldBeTrue();
        (await app.GetAsync("/")).Trim().ShouldBe("none");
    }

    [Theory]
    [InlineData("data")]
    [InlineData("backups")]
    public async Task WhatAnotherContainerHas_IsNotDeleted(string volume)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        await MadeAsync(app);
        var stranger = $"squid-e2e-stranger-{Guid.NewGuid():N}";
        Docker("create", "--name", stranger, "-v", $"{app.DatabaseContainer}-{volume}:/x", Client).ExitCode.ShouldBe(0);

        try
        {
            ShouldBeInUseBy(await DeleteAsync(app), stranger);
            ShouldBeWhole(app);
        }
        finally
        {
            Docker("rm", "-f", stranger);
        }
    }

    // The same names, made by somebody else or for another app: nothing goes, also not what would be this app's.
    [Theory]
    [InlineData("volume")]
    [InlineData("container")]
    public async Task WhatDoesNotSayThatItIsThisApps_IsNotDeleted_AndNothingElseEither(string foreign)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        await MadeAsync(app);
        Docker("rm", "-f", app.DatabaseContainer).ExitCode.ShouldBe(0);

        if (foreign == "container")
        {
            Docker("create", "--name", app.DatabaseContainer, Client).ExitCode.ShouldBe(0);
        }
        else
        {
            Docker("volume", "rm", $"{app.DatabaseContainer}-backups").ExitCode.ShouldBe(0);
            Docker("volume", "create", "--label", $"squid.database={app.ContainerName}", "--label", $"squid.project={app.ProjectId}", "--label", $"squid.environment={app.EnvironmentId + 1}", $"{app.DatabaseContainer}-backups").ExitCode.ShouldBe(0);
        }

        ShouldBeRefused(await DeleteAsync(app), AppDatabaseProblems.DatabaseNotThere);

        VolumesOf(app).Length.ShouldBe(2);
        app.ContainersOf().Contains(app.DatabaseContainer).ShouldBe(foreign == "container");
    }

    // Stopped after each step that removes something: the same request ends it.
    [Theory]
    [InlineData("stop squid-")]
    [InlineData("rm squid-")]
    [InlineData("-database-data")]
    public async Task OneThatWasStoppedInBetween_IsFinishedTheNextTime(string command)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = NewApp();
        await MadeAsync(app);

        var stopped = await DeleteAsync(app, After(app, command == "-database-data" ? "volume rm" : command.Replace("squid-", app.ContainerName), "exit 1"));

        stopped.Run.ExitCode.ShouldNotBe(0, stopped.Run.Describe("it must be stopped"));
        stopped.Answer.ShouldBeNull();
        VolumesOf(app).ShouldContain($"{app.DatabaseContainer}-backups");

        ShouldBeDone(await DeleteAsync(app));
        ShouldBeGone(app);
        HasNetwork(app).ShouldBeFalse();
    }
}
