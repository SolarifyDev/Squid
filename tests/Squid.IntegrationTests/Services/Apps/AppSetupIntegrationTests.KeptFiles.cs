using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps.Setups;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Publishing;

namespace Squid.IntegrationTests.Services.Apps;

/// <summary>The folder an app keeps, given with a run. The person is gone when it publishes, so the run has to know the three answers apart: nothing said, a folder, and none any more.</summary>
public partial class AppSetupIntegrationTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("/data", "/data")]
    [InlineData("", "")]
    public async Task TheKeptFolder_IsKnownToTheRun_AndPublishedWithIt(string given, string stored)
    {
        var (world, state) = await PublishedAppRunAsync(c => c.KeepFolder = given);

        state.Run.KeepFolder.ShouldBe(stored);
        (await InputAsync(state, PlanInputNames.KeepFolder)).ShouldBe(given);
        (await AppOfAsync(world, state.Run.ProjectId.ShouldNotBeNull())).KeepFolder.ShouldBe(given, "the page asks about written files until somebody answered");
    }

    // Published again after a repair, it still has it.
    [Fact]
    public async Task ARepairedRun_StillKeepsTheFolder()
    {
        var (_, first) = await PublishedAppRunAsync(c => c.KeepFolder = "/data");

        await FailAsync(first, ListensOn("3000"));
        await GoOnAsync();

        var second = await StateAsync(first.Run.Id);
        second.Attempt.Number.ShouldBe(2, $"{second.Run.ResultCode} {second.Run.ResultDetail}");
        (await InputAsync(second, PlanInputNames.KeepFolder)).ShouldBe("/data");
    }

    private Task<PublishAppResponseData> PublishKeepingAsync(World world, Person person, int projectId, string version, string folder) =>
        AsAsync(person, async mediator => (await mediator.SendAsync<PublishAppCommand, PublishAppResponse>(new PublishAppCommand { SpaceId = world.SpaceId, ProjectId = projectId, PackageId = AppPackage, Version = version, KeepFolder = folder })).Data);

    private async Task<string> KeptFolderAsync(int projectId)
    {
        var project = await ReadAsync(r => r.QueryNoTracking<Project>(p => p.Id == projectId).SingleAsync());

        return (await Run<IPublishedProjectDataProvider, Dictionary<int, string>>(p => p.FindEnvironmentVariableValuesAsync(project.VariableSetId, KeptFilesOfRelease.Variable, CancellationToken.None))).Values.Single();
    }

    // Its program is of then, its files are those of now: the version goes online again as a copy whose script takes them along.
    [Fact]
    public async Task GoingBackToAVersionFromBeforeTheFolder_PublishesItsFilesAgain_WithTheFolderKept()
    {
        var (world, projectId, _) = await SetUpWithPublishedAppAsync();
        await FinishAsync(await RunAgainAsync(world, projectId, "1.0.1", change: c => c.KeepFolder = "/data"));
        await GoOnAsync();

        var back = await RunAgainAsync(world, projectId);

        (back.Run.Status, back.Run.Version, back.Run.CopiedFrom).ShouldBe((AppSetupStatus.Waiting, "1.0.0.1", "1.0.0"), $"{back.Run.ResultCode} {back.Run.ResultDetail}");
        (await InputAsync(back, PlanInputNames.KeepFolder)).ShouldBe("/data");
        (await StepsReleasedAsync(projectId, "1.0.0.1")).ShouldContain(p => p.Contains(KeptFilesOfRelease.Variable));
        (await StepsReleasedAsync(projectId, "1.0.0")).ShouldNotContain(p => p.Contains(KeptFilesOfRelease.Variable));

        var versions = await VersionsAsync(AppPackage);
        versions.Single(v => v.Version == "1.0.0.1").Sha256.ShouldBe(versions.Single(v => v.Version == "1.0.0").Sha256);
    }

    // what the app keeps, what the key asks for → allowed
    [Theory]
    [InlineData(null, "/data", true)]
    [InlineData("/data", "/data/", true)]
    [InlineData("/data", null, true)]
    [InlineData("/data", "/other", false)]
    [InlineData("/data", "", false)]
    public async Task AKey_MayStartToKeepAFolder_AndNeverGivesOneUp(string before, string asked, bool isAllowed)
    {
        var (world, projectId, _) = await SetUpWithPublishedAppAsync();
        if (before != null) await PublishKeepingAsync(world, world.Owner, projectId, "1.0.1", before);
        var key = await WithKeyAsync(world.Owner);
        var runs = await CountAsync<AppSetupRun>();

        Task RunAsync() => StartAsync(world, key, c => (c.PackageId, c.ProjectId, c.Version, c.KeepFolder) = (AppPackage, projectId, "1.0.1", asked));

        if (isAllowed)
        {
            await PublishKeepingAsync(world, key, projectId, "1.0.1", asked);
            await RunAsync();
            return;
        }

        foreach (var act in new Func<Task>[] { () => PublishKeepingAsync(world, key, projectId, "1.0.1", asked), RunAsync })
        {
            var refused = await Should.ThrowAsync<RecipeInputInvalidException>(act);
            refused.ShouldSatisfyAllConditions(r => r.Input.ShouldBe(PlanInputNames.KeepFolder), r => r.Reason.ShouldContain($"'{before}'"));
        }

        (await CountAsync<AppSetupRun>()).ShouldBe(runs);
        (await KeptFolderAsync(projectId)).ShouldBe(before);
    }

    [Theory]
    [InlineData("/other")]
    [InlineData("")]
    public async Task APerson_MayChangeOrGiveUpTheFolder_AlsoWithARun(string asked)
    {
        var (world, projectId, _) = await SetUpWithPublishedAppAsync();
        await FinishAsync(await RunAgainAsync(world, projectId, "1.0.1", change: c => c.KeepFolder = "/data"));
        await GoOnAsync();

        var state = await RunAgainAsync(world, projectId, "1.0.1", change: c => c.KeepFolder = asked);

        state.Run.Status.ShouldBe(AppSetupStatus.Waiting, $"{state.Run.ResultCode} {state.Run.ResultDetail}");
        (await InputAsync(state, PlanInputNames.KeepFolder) ?? "").ShouldBe(asked);
    }
}
