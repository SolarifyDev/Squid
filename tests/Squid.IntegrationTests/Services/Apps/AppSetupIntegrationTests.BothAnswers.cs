using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;

namespace Squid.IntegrationTests.Services.Apps;

/// <summary>A project that needs two answers of a person: it has a value that looks private, and scripts an app never runs. And what a run does with the first when there is no encryption key to keep it with.</summary>
public partial class AppSetupIntegrationTests
{
    private async Task<World> SetUpWithScriptedSiteAsync()
    {
        var world = await SetUpAsync();

        await PushAsync(world.SpaceId, SitePackage, "1.0.0", Zip(("package.json", """{"name":"shop","scripts":{"build":"vite build"},"devDependencies":{"vite":"^7.0.0"}}"""), ("package-lock.json", """{"name":"shop","lockfileVersion":3,"packages":{}}"""), ("index.html", "one"), (".env", $"{PrivateName}={PrivateValue}\n"), ("PreDeploy.sh", "echo pre")));

        return world;
    }

    [Theory]
    [InlineData(false, false, typeof(PackageScriptsNotRunException))]
    [InlineData(false, true, typeof(PackageScriptsNotRunException))]
    [InlineData(true, false, typeof(PublicValuesNotConfirmedException))]
    [InlineData(true, true, null)]
    public async Task PublishedDirectly_ItNeedsBothAnswers_AndKeepsNothingOfOne(bool withoutScripts, bool confirms, Type refusal)
    {
        var world = await SetUpWithScriptedSiteAsync();
        var command = new PublishAppCommand { SpaceId = world.SpaceId, Name = "Shop", MachineId = world.MachineId, PackageId = SitePackage, Version = "1.0.0", PackageSha256 = await ShaOfAsync(), WithoutPackageScripts = withoutScripts, ConfirmedPublicNames = confirms ? [PrivateName] : [] };

        var answer = await Record.ExceptionAsync(() => AsAsync(world.Owner, mediator => mediator.SendAsync<PublishAppCommand, PublishAppResponse>(command)));

        answer?.GetType().ShouldBe(refusal);
        (await ConfirmationsAsync(), (await MadeAsync()).Projects).ShouldBe(refusal == null ? (1, 1) : (0, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARun_NeedsBothAnswers(bool withoutScripts)
    {
        var world = await SetUpWithScriptedSiteAsync();
        var sha256 = await ShaOfAsync();

        var run = await StartAsync(world, change: c => (c.PackageId, c.PackageSha256, c.ConfirmedPublicNames, c.WithoutPackageScripts) = (SitePackage, sha256, [PrivateName], withoutScripts));
        await RunQueuedAsync();

        var state = await StateAsync(run.Id);
        (state.Run.Status, state.Run.ResultCode).ShouldBe(withoutScripts ? (AppSetupStatus.Waiting, null) : (AppSetupStatus.Failed, AppSetupResultCodes.PackageScriptsNotRun), state.Run.ResultDetail);
    }

    // ── No encryption key ─────────────────────────────────

    // A run publishes later, up to five times, and could not find the confirmation again. So it is not made, and the person is told to publish directly.
    [Fact]
    public async Task WithoutAKey_ARunThatNeedsAConfirmation_IsNotMade_AndPublishingDirectlyAsksEveryTime()
    {
        Server.HasNoKey = true;
        var world = await SetUpWithSiteAsync();
        var sha256 = await ShaOfAsync();

        (await Should.ThrowAsync<PublicValuesNotConfirmedException>(() => StartSiteAsync(world, sha256: sha256))).Message.ShouldContain(PublicValuesNotConfirmedException.NothingToKeepItWith);
        (await CountAsync<AppSetupRun>()).ShouldBe(0);

        var published = await PublishSiteAsync(world, sha256: sha256);

        await Should.ThrowAsync<PublicValuesNotConfirmedException>(() => PublishSiteAsync(world, projectId: published.ProjectId));
        (await PublishSiteAsync(world, sha256: sha256, projectId: published.ProjectId)).ReleaseId.ShouldBe(published.ReleaseId);
        (await ConfirmationsAsync()).ShouldBe(0);
    }

    // Squid does not change the port of an app it builds: the recipe takes none. So no second publish asks for a confirmation that is gone, and the run ends with what the deployment said.
    // Once the recipe takes a port, this run has a second publish, and has to end with a reason that still tells of the first.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABuiltAppOnAnotherPort_EndsWithThat_AlsoWhenTheKeyIsGone(bool keyIsGone)
    {
        var world = await SetUpWithSiteAsync();
        var run = await StartSiteAsync(world, sha256: await ShaOfAsync());
        await RunQueuedAsync();

        Server.HasNoKey = keyIsGone;
        await FailAsync(await StateAsync(run.Id), ListensOn("3000"));
        await GoOnAsync();

        var after = await StateAsync(run.Id);
        (after.Run.Status, after.Run.ResultCode, after.Run.ResultDetail, after.Attempt.Number).ShouldBe((AppSetupStatus.Failed, PublishFailureCodes.PortMismatch, "3000", 1));
    }

    [Fact]
    public async Task AKeyThatIsGoneBeforeTheRunPublishes_EndsIt_WithTheNameOfTheValue()
    {
        var world = await SetUpWithSiteAsync();
        var run = await StartSiteAsync(world, sha256: await ShaOfAsync());

        Server.HasNoKey = true;
        await RunQueuedAsync();

        var after = await StateAsync(run.Id);
        (after.Run.Status, after.Run.ResultCode).ShouldBe((AppSetupStatus.Failed, AppSetupResultCodes.PublicValuesNotConfirmed));
        after.Run.ResultDetail.ShouldContain(PrivateName);
        (await MadeAsync()).ShouldBe(new Made(0, 0, 0, 0));
    }
}
