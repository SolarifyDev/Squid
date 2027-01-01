using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.Apps.Setups;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;

namespace Squid.IntegrationTests.Services.Apps;

/// <summary>An app of several parts from its own page: the run keeps the list it was given, publishes with it, and the app answers with what is used.</summary>
public partial class AppSetupIntegrationTests
{
    private static AppPart Api(int? port = 8080, string healthPath = null) => new() { Name = "api", Dockerfile = "Dockerfile", Port = port, Public = true, HealthPath = healthPath };

    private static readonly AppPart Worker = new() { Name = "worker", Dockerfile = "Dockerfile", Command = "work #{Name} --all" };

    [Fact]
    public async Task TheParts_GoWithTheRun_AndStayWithTheApp_UntilOthersAreGiven()
    {
        var (world, first) = await PublishedAppRunAsync(c => c.Parts = [Api(healthPath: "/up"), Worker]);
        var projectId = first.Run.ProjectId.Value;

        AppSetupProjection.Describe(first).Parts.ShouldBe([Api(healthPath: "/up"), Worker]);
        (await AppOfAsync(world, projectId)).ShouldSatisfyAllConditions(a => a.Parts.ShouldBe([Api(healthPath: "/up"), Worker]), a => (a.ContainerPort, a.HealthPath).ShouldBe((8080, "/up")));

        await FinishAsync(first);
        await GoOnAsync();

        var second = await RunAgainAsync(world, projectId, "1.0.1");
        AppSetupProjection.Describe(second).Parts.ShouldBeNull("nothing was said about them");
        (await AppOfAsync(world, projectId)).Parts.ShouldBe([Api(healthPath: "/up"), Worker]);

        await FinishAsync(second);
        await GoOnAsync();

        await PushAsync(world.SpaceId, AppPackage, "1.0.2", Zip(("Dockerfile", "FROM busybox\nEXPOSE 8080\nLABEL v=2\n")));
        AppSetupProjection.Describe(await RunAgainAsync(world, projectId, "1.0.2", change: c => c.Parts = [])).Parts.ShouldBeEmpty();
        (await AppOfAsync(world, projectId)).Parts.ShouldBeNull();
    }

    // The port of the environment wins on the server, so a list that only it changed would change nothing.
    [Theory]
    [InlineData(null, 9000)]
    [InlineData(9100, 9100)]
    public async Task APortChangedInTheList_IsUsed_UnlessOneIsGivenByName(int? named, int expected)
    {
        var (world, first) = await PublishedAppRunAsync(c => c.Parts = [Api(), Worker]);

        await FinishAsync(first);
        await GoOnAsync();

        var second = await RunAgainAsync(world, first.Run.ProjectId.Value, "1.0.1", change: c => (c.Parts, c.ContainerPort) = ([Api(9000), Worker], named));

        second.Run.Status.ShouldBe(AppSetupStatus.Waiting, second.Run.ResultDetail);
        (await InputAsync(second, PlanInputNames.ContainerPort)).ShouldBe($"{expected}");
        (await AppOfAsync(world, first.Run.ProjectId.Value)).Parts[0].Port.ShouldBe(expected);
    }

    private async Task<(World World, AppSetupState Second)> ChangePartsAsync(List<AppPart> before, Action<StartAppSetupCommand> change)
    {
        var (world, first) = await PublishedAppRunAsync(c => (c.Parts, c.ContainerPort, c.HealthPath) = (before, before == null ? 8080 : null, before == null ? "/up" : null));

        await FinishAsync(first);
        await GoOnAsync();

        return (world, await RunAgainAsync(world, first.Run.ProjectId.Value, "1.0.1", change: change));
    }

    [Fact]
    public async Task WhatTheListNoLongerSays_IsTakenAway()
    {
        var (world, second) = await ChangePartsAsync([Api(healthPath: "/up"), Worker], c => c.Parts = [Api(), Worker]);

        (await InputAsync(second, PlanInputNames.HealthPath)).ShouldBeNullOrEmpty();
        (await AppOfAsync(world, second.Run.ProjectId.Value)).Parts[0].HealthPath.ShouldBeNull();
    }

    [Fact]
    public async Task AnotherPublicPartWithoutAPort_IsRefused_AndDoesNotGetThePortOfTheOneBefore()
    {
        var (world, second) = await ChangePartsAsync([Api(), Worker], c => c.Parts = [Api() with { Public = false }, Worker with { Public = true }]);

        second.Run.Status.ShouldBe(AppSetupStatus.Failed);
        second.Run.ResultDetail.ShouldContain("worker");
        (await AppOfAsync(world, second.Run.ProjectId.Value)).ContainerPort.ShouldBe(8080, "a refused publish changes nothing");
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData(9100, "9100")]
    public async Task OneProgramAgain_DoesNotKeepThePortOfAPart(int? named, string expected)
    {
        var (_, second) = await ChangePartsAsync([Api(), Worker], c => (c.Parts, c.ContainerPort) = ([], named));

        (await InputAsync(second, PlanInputNames.ContainerPort) ?? string.Empty).ShouldBe(expected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAppThatNeverHadParts_KeepsItsPortAndPage(bool saysOneProgram)
    {
        var (_, second) = await ChangePartsAsync(null, c => c.Parts = saysOneProgram ? [] : null);

        (await InputAsync(second, PlanInputNames.ContainerPort), await InputAsync(second, PlanInputNames.HealthPath)).ShouldBe(("8080", "/up"));
    }

    [Fact]
    public async Task ARepairedPort_WinsOverTheListOfTheRun()
    {
        var (world, first) = await PublishedAppRunAsync(c => c.Parts = [Api(), Worker]);

        await FailAsync(first, ListensOn("3000"));
        await GoOnAsync();

        var second = await StateAsync(first.Run.Id);
        (second.Run.Status, second.Attempt.Number, second.Attempt.ChangedFrom, second.Attempt.ChangedTo).ShouldBe((AppSetupStatus.Waiting, 2, "8080", "3000"), $"{second.Run.ResultCode} {second.Run.ResultDetail}");
        (await AppOfAsync(world, first.Run.ProjectId.Value)).Parts.ShouldBe([Api(3000), Worker]);
    }

    [Fact]
    public async Task PartsAVersionWasPublishedWithout_MakeItAVersionOfItsOwn()
    {
        var (world, projectId, _) = await SetUpWithPublishedAppAsync();

        var state = await RunAgainAsync(world, projectId, change: c => c.Parts = [Api(), Worker]);

        (state.Run.Status, state.Run.Version, state.Run.CopiedFrom).ShouldBe((AppSetupStatus.Waiting, "1.0.0.1", "1.0.0"), $"{state.Run.ResultCode} {state.Run.ResultDetail}");
        (await AppOfAsync(world, projectId)).Parts.ShouldBe([Api(), Worker]);
    }

    [Fact]
    public async Task AListNoAppCanHave_IsRefusedAtOnce_AndNoRunIsStarted()
    {
        var world = await SetUpWithAppAsync();

        (await Should.ThrowAsync<RecipeInputInvalidException>(() => StartAsync(world, change: c => (c.PackageId, c.Parts) = (AppPackage, [Worker, Worker with { Name = "mailer" }])))).Reason.ShouldContain("no part is public");

        (await ReadAsync(r => r.QueryNoTracking<AppSetupRun>(_ => true).CountAsync())).ShouldBe(0);
    }

    // The same request without a run, as an API client sends it.
    [Fact]
    public async Task PublishedAtOnce_TheAppHasItsPartsToo()
    {
        var world = await SetUpWithAppAsync();
        var command = new PublishAppCommand { SpaceId = world.SpaceId, Name = "Shop", MachineId = world.MachineId, PackageId = AppPackage, Version = "1.0.0", Parts = [Api(), Worker] };

        var app = await AsAsync(world.Owner, async mediator => (await mediator.SendAsync<PublishAppCommand, PublishAppResponse>(command)).Data);

        (await AppOfAsync(world, app.ProjectId)).Parts.ShouldBe([Api(), Worker]);
    }
}
