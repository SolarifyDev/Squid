using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Publishing;

namespace Squid.IntegrationTests.Services.Apps;

/// <summary>A run that builds a version anew. Real PostgreSQL and permissions; nothing is built or deployed.</summary>
public partial class AppSetupIntegrationTests
{
    private async Task<int> ReleasesAsync(int projectId) => await ReadAsync(r => r.QueryNoTracking<Release>(x => x.ProjectId == projectId).CountAsync());

    // The person is gone when the run publishes, so the run has to know. The next publish of the same version uses the image again.
    [Fact]
    public async Task ARunThatBuildsAgain_SaysSoToItsPublish_AndTheNextDoesNot()
    {
        var world = await SetUpAsync();
        await PushAsync(world.SpaceId, SitePackage, "1.0.0", ShopSite("package-lock.json"));
        var app = await PublishSiteAsync(world);

        async Task<string> RunAsync(bool again)
        {
            var started = await StartAsync(world, change: c => (c.ProjectId, c.PackageId, c.Version, c.BuildAgain) = (app.ProjectId, SitePackage, "1.0.0", again));
            await RunQueuedAsync();

            var state = await StateAsync(started.Id);
            (state.Run.Status, state.Run.BuildAgainRequest != null, state.Run.CopiedFrom).ShouldBe((AppSetupStatus.Waiting, again, null), $"{state.Run.ResultCode} {state.Run.ResultDetail}");

            var value = await InputAsync(state, PlanInputNames.BuildAgain);
            await FinishAsync(state);
            await GoOnAsync();

            return value;
        }

        (await RunAsync(again: true)).ShouldStartWith("1.0.0 ");
        (await RunAsync(again: false)).ShouldBeNullOrEmpty();
        (await ReleasesAsync(app.ProjectId)).ShouldBe(1, "it is the same version");
    }

    // Another port needs no other image: each repair would else build everything once more.
    [Fact]
    public async Task ARunThatRepairsThePort_IsOneRequest()
    {
        var world = await SetUpAsync();
        await PushAsync(world.SpaceId, SitePackage, "1.0.0", Zip(("main.txt", "one")));
        await PushAsync(world.SpaceId, SitePackage, "1.0.1", Zip(("main.txt", "two")));
        var app = await AsAsync(world.Owner, async mediator => (await mediator.SendAsync<PublishAppCommand, PublishAppResponse>(new PublishAppCommand { SpaceId = world.SpaceId, Name = "Shop", MachineId = world.MachineId, PackageId = SitePackage, Version = "1.0.0", Dockerfile = "FROM busybox:1.36\nEXPOSE 8080\nCMD [\"httpd\", \"-f\"]\n" })).Data);
        var started = await StartAsync(world, change: c => (c.ProjectId, c.PackageId, c.Version, c.ContainerPort, c.BuildAgain) = (app.ProjectId, SitePackage, "1.0.1", 8080, true));
        await RunQueuedAsync();

        var first = await StateAsync(started.Id);
        var value = await InputAsync(first, PlanInputNames.BuildAgain);
        await FailAsync(first, ListensOn("3000"));
        await GoOnAsync();

        var second = await StateAsync(started.Id);
        (second.Run.Status, second.Attempt.Number).ShouldBe((AppSetupStatus.Waiting, 2), $"{second.Run.ResultCode} {second.Run.ResultDetail}");
        (await InputAsync(second, PlanInputNames.ContainerPort)).ShouldBe("3000");
        value.ShouldStartWith("1.0.1 ");
        (await InputAsync(second, PlanInputNames.BuildAgain)).ShouldBe(value);
    }

    [Fact]
    public async Task ARunOfAnAppWithItsOwnDockerfile_IsRefused()
    {
        var world = await SetUpWithAppAsync();
        var started = await StartAsync(world, change: c => (c.PackageId, c.BuildAgain) = (AppPackage, true));
        await RunQueuedAsync();

        var shown = await ShownAsync(started.Id);

        shown.Status.ShouldBe(AppSetupStatus.Failed);
        shown.Help.Fields.ShouldBe(["buildAgain"]);
    }

    // An older server beside this one writes its rows without the column.
    [Fact]
    public async Task ARunOfAnOlderServer_DoesNotBuildAgain()
    {
        var column = await Run<SquidDbContext, string>(db => db.Database.SqlQuery<string>($"SELECT is_nullable || ' ' || COALESCE(column_default, 'none') AS \"Value\" FROM information_schema.columns WHERE table_name = 'app_setup_run' AND column_name = 'build_again_request'").SingleAsync());

        column.ShouldBe("YES none");
    }
}
